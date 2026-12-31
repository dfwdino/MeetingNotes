using MeetingNotes.Models;
using MeetingNotes.Services;
using MeetingNotes.ViewModels;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using WpfButton = System.Windows.Controls.Button;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;

namespace MeetingNotes.Views;

public partial class MeetingDetailView : Page
{
    private readonly DatabaseService _db;
    private readonly ILlmService _llm;
    private readonly AppSettings _settings;
    private readonly EncryptionService _encryption = new();
    private MeetingViewModel? _meetingVm;
    private bool _notesChanged;
    private bool _suppressNoteChange;
    private bool _suppressEncryptEvent;
    private bool _showTimestamps = true;
    private System.Windows.Threading.DispatcherTimer? _saveTimer;
    // Decrypted content held in memory only (never written back to DB)
    private string? _decryptedTranscript;
    private string? _decryptedSummary;
    private string? _decryptedNotes;
    private byte[]? _dataKey;

    public event EventHandler<Meeting>? MeetingSplit;

    public MeetingDetailView(DatabaseService db, ILlmService llm, AppSettings settings)
    {
        InitializeComponent();
        _db = db;
        _llm = llm;
        _settings = settings;
        SetupSaveTimer();
        SetupFind();
        ApplyTextSize(_settings.ContentTextScale);
    }

    private const int MinTextScale = 80;
    private const int MaxTextScale = 200;
    private const int TextScaleStep = 10;

    // A zoom rather than a font change, so the sizes saved inside the notes' RTF stay untouched
    private void ApplyTextSize(int percent)
    {
        percent = Math.Clamp(percent, MinTextScale, MaxTextScale);
        _settings.ContentTextScale = percent;

        var zoom = new System.Windows.Media.ScaleTransform(percent / 100.0, percent / 100.0);
        MyNotesBox.LayoutTransform     = zoom;
        TranscriptText.LayoutTransform = zoom;
        SummaryCards.LayoutTransform   = zoom;
        ChatMessages.LayoutTransform   = zoom;

        TextSizeButton.Content      = $"{percent}%";
        SmallerTextButton.IsEnabled = percent > MinTextScale;
        LargerTextButton.IsEnabled  = percent < MaxTextScale;
    }

    private void ChangeTextSize(int percent)
    {
        var previous = _settings.ContentTextScale;
        ApplyTextSize(percent);
        if (_settings.ContentTextScale != previous)
            SettingsService.Save(_settings);
    }

    private void SmallerText_Click(object sender, RoutedEventArgs e) => ChangeTextSize(_settings.ContentTextScale - TextScaleStep);
    private void LargerText_Click(object sender, RoutedEventArgs e) => ChangeTextSize(_settings.ContentTextScale + TextScaleStep);
    private void ResetText_Click(object sender, RoutedEventArgs e) => ChangeTextSize(100);

    private void Page_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || TextSizePanel.Visibility != Visibility.Visible) return;

        ChangeTextSize(_settings.ContentTextScale + (e.Delta > 0 ? TextScaleStep : -TextScaleStep));
        e.Handled = true;
    }

    public async void LoadMeeting(MeetingViewModel vm)
    {
        _meetingVm = vm;
        ClearDecryptedState();

        // AI Only=0, Transcription Only=1, Both=2; default tracks RunAiByDefault.
        // Must be set BEFORE the first await — a fast user can click "Record Ready"
        // before the async continuation runs, and GetReprocessMode must never see
        // an uninitialized combo (that ran AI on meetings marked Transcription Only).
        ReprocessModeComboBox.SelectedIndex = _settings.RunAiByDefault ? 0 : 1;

        // List queries omit the heavy text columns (transcript/summary/notes),
        // so hydrate the VM from the full DB row before anything reads them.
        var full = await _db.GetMeetingAsync(vm.Id);
        if (full is not null)
        {
            vm.Transcript    = full.Transcript;
            vm.Summary       = full.Summary;
            vm.MyNotes       = full.MyNotes;
            vm.AudioFilePath    = full.AudioFilePath;
            vm.IsEncrypted      = full.IsEncrypted;
            vm.PendingReEncrypt = full.PendingReEncrypt;
            vm.Status           = full.Status;
        }

        TitleText.Text = vm.Title;
        Steps.Step = vm.Status switch
        {
            MeetingStatus.Ready      => 2,
            MeetingStatus.Processing => 1,
            _                        => 0
        };
        MetaText.Text = string.IsNullOrEmpty(vm.DurationDisplay)
                            ? vm.DateDisplay
                            : $"{vm.DateDisplay}  ({vm.DurationDisplay})";

        // Collapse before the default-tab switch below; SwitchTab() re-shows it
        // when the Transcript tab is the one selected on load.
        SplitButton.Visibility = Visibility.Collapsed;

        if (vm.IsEncrypted)
        {
            ShowEncryptedState();
        }
        else
        {
            ShowUnencryptedState(vm);
            PendingReEncryptBanner.Visibility = vm.PendingReEncrypt ? Visibility.Visible : Visibility.Collapsed;
            LoadRichText(vm.MyNotes);
            TranscriptText.Text = AddLineSpacing(ApplyTimestampFilter(vm.Transcript));
            ShowSummary(vm.Summary);

            // Show appropriate default tab
            if (vm.Status == MeetingStatus.Ready)
                SwitchTab(string.IsNullOrWhiteSpace(vm.Summary) ? "Transcript" : "Summary");
            else if (vm.Status == MeetingStatus.New)
                ShowReadyScreen();
            else
                SwitchTab("MyNotes");
        }

        // Encrypted meetings: chat is loaded (decrypted) only after the user unlocks
        if (!vm.IsEncrypted)
            await LoadChatHistoryAsync(vm.Id);

        var hasContent = vm.Status != MeetingStatus.New;
        var showActions = hasContent && !vm.IsEncrypted;
        // The mode dropdown also applies to new recordings (RecordButton_Click reads it),
        // so it stays visible in the Record Ready state — only encrypted meetings hide it.
        var showMode = !vm.IsEncrypted;
        ExportButton.Visibility          = showActions ? Visibility.Visible : Visibility.Collapsed;
        ModePanel.Visibility             = showMode ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility            = vm.IsEncrypted ? Visibility.Collapsed : Visibility.Visible;
        ReprocessButton.Visibility       = showActions ? Visibility.Visible : Visibility.Collapsed;

        var hasAudio = !vm.IsEncrypted && !string.IsNullOrEmpty(vm.AudioFilePath) && File.Exists(vm.AudioFilePath);
        PlayAudioButton.Visibility = hasAudio ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlayAudioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingVm?.AudioFilePath is not { } path || !File.Exists(path)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Could not open audio file: {ex.Message}", "Playback Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Encryption state helpers ──────────────────────────────────────────

    private void ShowEncryptedState()
    {
        PlayAudioButton.Visibility = Visibility.Collapsed;   // encrypting deletes the audio
        RelockButton.Visibility = Visibility.Collapsed;
        MoreButton.IsChecked = false;
        MoreButton.Visibility = Visibility.Collapsed;
        EncryptedBadgeText.Text = "Encrypted";

        EncryptMeetingCheckBox.Visibility = Visibility.Collapsed;
        EncryptedBadge.Visibility = Visibility.Visible;
        EncryptedOverlay.Visibility = Visibility.Visible;
        TabBar.Visibility = Visibility.Collapsed;
        FindBar.Visibility = Visibility.Collapsed;
        MyNotesPanel.Visibility = Visibility.Collapsed;
        TranscriptPanel.Visibility = Visibility.Collapsed;
        SummaryPanel.Visibility = Visibility.Collapsed;
        ChatPanel.Visibility = Visibility.Collapsed;
        NewMeetingPanel.Visibility = Visibility.Collapsed;
        TabChat.Visibility = Visibility.Collapsed;
        ReSummarizeButton.Visibility = Visibility.Collapsed;
        PendingReEncryptBanner.Visibility = Visibility.Collapsed;

        // Locking drops any content that was held decrypted in memory/UI.
        ClearDecryptedState();
    }

    private void ShowUnencryptedState(MeetingViewModel vm)
    {
        EncryptMeetingCheckBox.Visibility = Visibility.Visible;
        EncryptedBadge.Visibility = Visibility.Collapsed;
        EncryptedOverlay.Visibility = Visibility.Collapsed;
        TabBar.Visibility = Visibility.Visible;
        TabChat.Visibility = Visibility.Visible;

        // Only pre-check the box for a brand-new meeting about to be recorded — pre-checking
        // it on an existing Ready meeting would show "checked" on content that isn't actually
        // encrypted yet (and checking it here wouldn't encrypt anything for a Ready meeting).
        _suppressEncryptEvent = true;
        EncryptMeetingCheckBox.IsChecked = vm.Status == MeetingStatus.New && _settings.EncryptMeetingByDefault;
        _suppressEncryptEvent = false;
    }

    /// <summary>Drops decrypted content held only in memory/UI (called on lock and on load).</summary>
    private void ClearDecryptedState()
    {
        if (_dataKey is not null)
        {
            CryptographicOperations.ZeroMemory(_dataKey);
            _dataKey = null;
        }
        _decryptedTranscript = null;
        _decryptedSummary = null;
        _decryptedNotes = null;

        _suppressNoteChange = true;
        try { MyNotesBox.Document.Blocks.Clear(); }
        finally { _suppressNoteChange = false; }
        FindBox.Text = string.Empty;
        TranscriptText.Text = string.Empty;
        ShowSummary(null);
        ChatSearchBox.Text = string.Empty;
        ChatMessages.Children.Clear();
    }

    // ── Encrypt checkbox ──────────────────────────────────────────────────

    private async void EncryptCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEncryptEvent || _meetingVm is null) return;
        if (_meetingVm.Status == MeetingStatus.Ready) MoreButton.IsChecked = false;
        // Only encrypt immediately if the meeting already has content (Ready)
        if (_meetingVm.Status == MeetingStatus.Ready)
            await EncryptMeetingNowAsync();
        // For non-Ready meetings the flag is just stored and picked up when Record is clicked
    }

    private void EncryptCheckBox_Unchecked(object sender, RoutedEventArgs e)
    {
        // Nothing to do — just a flag for future recording
    }

    private async void PendingReEncryptButton_Click(object sender, RoutedEventArgs e) =>
        await EncryptMeetingNowAsync(skipConfirm: true);

    /// <summary>
    /// Encrypts the current meeting immediately, deletes audio, and updates the UI.
    /// </summary>
    /// <param name="skipConfirm">
    /// Skip the "this is permanent" warning — used when the user already confirmed this
    /// exact action (auto re-encrypt after a re-record, or completing a pending re-encrypt).
    /// </param>
    public async Task EncryptMeetingNowAsync(bool skipConfirm = false)
    {
        if (_meetingVm is null) return;

        if (!skipConfirm)
        {
            var confirm = System.Windows.MessageBox.Show(
                "Encrypting this meeting is permanent and cannot be undone.\n\n" +
                "The audio recording will be deleted from disk (not securely wiped) and will not be able to be transcribed again.\n\n" +
                "All text content — transcript, summary, notes, and chat history — will be\n" +
                "encrypted and stored securely. You will need your password to view them.\n\n" +
                "Continue with encryption?",
                "Encrypt Meeting",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                EncryptMeetingCheckBox.IsChecked = false;
                return;
            }
        }

        var dialog = new EncryptPasswordDialog { Owner = Window.GetWindow(this), IsEncryptMode = true };
        if (dialog.ShowDialog() != true)
        {
            // User cancelled — uncheck the box. If this meeting is PendingReEncrypt, it stays
            // that way (and the banner keeps prompting) until they actually set a password.
            EncryptMeetingCheckBox.IsChecked = false;
            return;
        }

        var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
        if (meeting is null) return;

        try
        {
            var salt = _encryption.GenerateSalt();
            var kek = _encryption.DeriveKeyFromPassword(dialog.EnteredPassword, salt);
            var dataKey = _encryption.GenerateDataKey();
            var wrappedKey = _encryption.WrapKey(dataKey, kek);

            meeting.Transcript = _encryption.EncryptText(meeting.Transcript, dataKey);
            meeting.Summary    = _encryption.EncryptText(meeting.Summary, dataKey);
            meeting.MyNotes    = _encryption.EncryptText(meeting.MyNotes, dataKey);

            meeting.IsEncrypted     = true;
            meeting.EncryptionSalt  = Convert.ToBase64String(salt);
            meeting.EncryptedDataKey = Convert.ToBase64String(wrappedKey);
            meeting.PendingReEncrypt = false;

            // Delete audio files — required when encrypting
            DeleteMeetingAudio(meeting);

            await _db.UpdateMeetingAsync(meeting);

            // Update the VM so the list item reflects encrypted status
            _meetingVm.IsEncrypted = true;
            _meetingVm.PendingReEncrypt = false;
            _meetingVm.AudioFilePath = null;
            _meetingVm.Transcript = meeting.Transcript;
            _meetingVm.Summary    = meeting.Summary;
            _meetingVm.MyNotes    = meeting.MyNotes;

            // Encrypt chat messages in place — same dataKey as the rest of the meeting
            var chatMessages = await _db.GetChatMessagesAsync(_meetingVm.Id);
            foreach (var chatMsg in chatMessages)
            {
                chatMsg.Content = _encryption.EncryptText(chatMsg.Content, dataKey) ?? string.Empty;
                await _db.UpdateChatMessageAsync(chatMsg);
            }
            ChatMessages.Children.Clear();

            ShowEncryptedState();
            NewMeetingPanel.Visibility       = Visibility.Collapsed;
            ReprocessButton.Visibility       = Visibility.Collapsed;
            ExportButton.Visibility          = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            EncryptMeetingCheckBox.IsChecked = false;
            System.Windows.MessageBox.Show($"Encryption failed: {ex.Message}", "Encryption Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void DeleteMeetingAudio(Meeting meeting)
    {
        if (!string.IsNullOrEmpty(meeting.AudioFilePaths))
        {
            foreach (var path in meeting.AudioFilePaths.Split(';',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                TryDeleteFile(path);
        }
        else
        {
            TryDeleteFile(meeting.AudioFilePath);
        }
        meeting.AudioFilePath  = null;
        meeting.AudioFilePaths = null;
    }

    private static void TryDeleteFile(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            try { File.Delete(path); } catch { }
    }

    // ── Unlock ────────────────────────────────────────────────────────────

    private async void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingVm is null) return;

        var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
        if (meeting?.EncryptionSalt is null || meeting.EncryptedDataKey is null) return;

        // Reopen the password dialog immediately with the error shown inline instead of
        // popping a separate MessageBox on top of it — one less click for a typo'd password.
        string? error = null;
        while (true)
        {
            var dialog = new EncryptPasswordDialog
            {
                Owner = Window.GetWindow(this), IsEncryptMode = false, InitialError = error
            };
            if (dialog.ShowDialog() != true) return;

            try
            {
                var salt = Convert.FromBase64String(meeting.EncryptionSalt);
                var kek = _encryption.DeriveKeyFromPassword(dialog.EnteredPassword, salt);
                var wrappedKey = Convert.FromBase64String(meeting.EncryptedDataKey);
                var dataKey = _encryption.UnwrapKey(wrappedKey, kek);
                _dataKey = dataKey;

                _decryptedTranscript = _encryption.DecryptText(meeting.Transcript, dataKey);
                _decryptedSummary    = _encryption.DecryptText(meeting.Summary, dataKey);
                _decryptedNotes      = _encryption.DecryptText(meeting.MyNotes, dataKey);

                // Show content in tabs (in-memory only, not saved back to DB)
                EncryptedOverlay.Visibility = Visibility.Collapsed;
                EncryptedBadge.Visibility = Visibility.Collapsed;
                EncryptMeetingCheckBox.Visibility = Visibility.Collapsed;
                TabBar.Visibility = Visibility.Visible;
                TabChat.Visibility = Visibility.Visible;
                MoreButton.Visibility = Visibility.Visible;
                ModePanel.Visibility = Visibility.Collapsed;
                if (!string.IsNullOrWhiteSpace(_decryptedTranscript))
                    ReSummarizeButton.Visibility = Visibility.Visible;

                // Show a "locked" badge to remind user content is temporarily decrypted
                ShowUnlockedBadge();

                LoadRichText(_decryptedNotes);
                TranscriptText.Text = AddLineSpacing(ApplyTimestampFilter(_decryptedTranscript));
                ShowSummary(_decryptedSummary);

                await LoadDecryptedChatHistoryAsync(_meetingVm.Id, dataKey);
                SwitchTab(string.IsNullOrWhiteSpace(_decryptedSummary) ? "Transcript" : "Summary");
                return;
            }
            catch (CryptographicException)
            {
                error = "Incorrect password. Please try again.";
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to decrypt: {ex.Message}", "Decryption Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
    }

    private void ShowUnlockedBadge()
    {
        EncryptedBadge.Visibility = Visibility.Visible;
        EncryptedBadgeText.Text = "Unlocked";
        RelockButton.Visibility = Visibility.Visible;
    }

    private async void RelockButton_Click(object sender, RoutedEventArgs e)
    {
        MoreButton.IsChecked = false;
        _saveTimer?.Stop();
        if (_notesChanged)
            await AutoSaveAsync();
        if (_meetingVm is not null)
            LoadMeeting(_meetingVm);
    }

    private async Task LoadChatHistoryAsync(int meetingId)
    {
        ChatSearchBox.Text = string.Empty;
        ChatMessages.Children.Clear();
        var messages = await _db.GetChatMessagesAsync(meetingId);
        foreach (var msg in messages)
            AddChatBubble(msg.Role == ChatRole.User ? "You" : "AI", msg.Content, msg.Role == ChatRole.User);
    }

    private async Task LoadDecryptedChatHistoryAsync(int meetingId, byte[] dataKey)
    {
        ChatSearchBox.Text = string.Empty;
        ChatMessages.Children.Clear();
        var messages = await _db.GetChatMessagesAsync(meetingId);
        foreach (var msg in messages)
        {
            string content;
            try { content = _encryption.DecryptText(msg.Content, dataKey) ?? string.Empty; }
            catch { content = string.Empty; }
            AddChatBubble(msg.Role == ChatRole.User ? "You" : "AI", content, msg.Role == ChatRole.User);
        }
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string tab)
            SwitchTab(tab);
    }

    private void SwitchTab(string tab)
    {
        MyNotesPanel.Visibility    = tab == "MyNotes"    ? Visibility.Visible : Visibility.Collapsed;
        TranscriptPanel.Visibility = tab == "Transcript" ? Visibility.Visible : Visibility.Collapsed;
        SummaryPanel.Visibility    = tab == "Summary"    ? Visibility.Visible : Visibility.Collapsed;
        ChatPanel.Visibility       = tab == "Chat"       ? Visibility.Visible : Visibility.Collapsed;
        NewMeetingPanel.Visibility = Visibility.Collapsed;

        var canSplit = tab == "Transcript"
            && _meetingVm?.IsEncrypted == false
            && !string.IsNullOrWhiteSpace(_meetingVm?.Transcript);
        SplitButton.Visibility = canSplit ? Visibility.Visible : Visibility.Collapsed;

        FindBar.Visibility = tab is "Summary" or "Transcript" ? Visibility.Visible : Visibility.Collapsed;
        RefreshFind(jump: true);

        HighlightTab(tab);
    }

    private void HighlightTab(string? tab)
    {
        foreach (var btn in new[] { TabMyNotes, TabTranscript, TabSummary, TabChat })
        {
            var active = btn.Tag?.ToString() == tab;
            btn.SetResourceReference(BackgroundProperty, active ? "PanelBackgroundBrush" : "TransparentBrush");
        }
    }

    private void ShowReadyScreen()
    {
        MyNotesPanel.Visibility    = Visibility.Collapsed;
        TranscriptPanel.Visibility = Visibility.Collapsed;
        SummaryPanel.Visibility    = Visibility.Collapsed;
        ChatPanel.Visibility       = Visibility.Collapsed;
        NewMeetingPanel.Visibility = Visibility.Visible;
        FindBar.Visibility = Visibility.Collapsed;
        HighlightTab(null);
    }

    private void ShowSummary(string? text)
    {
        SummaryCards.ItemsSource = SummaryFormatter.Parse(text);
        RefreshFind(jump: false);
    }

    private (bool runAI, bool forceTranscribe) GetReprocessMode()
    {
        var label = (ReprocessModeComboBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString();
        return label switch
        {
            "Transcription Only" => (false, true),
            "Both"               => (true,  true),
            "AI Only"            => (true,  false), // reuse existing transcript
            // Combo somehow not initialized — fall back to the user's setting, never force AI on
            _                    => (_settings.RunAiByDefault, true),
        };
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingVm is null) return;

        bool wasEncrypted = _meetingVm.IsEncrypted;
        // The Encrypt checkbox only matters for meetings that aren't already encrypted —
        // a re-record of an encrypted meeting always re-encrypts regardless of its state.
        bool encryptAfter = wasEncrypted || EncryptMeetingCheckBox.IsChecked == true;

        if (wasEncrypted)
        {
            if (_dataKey is null)
            {
                System.Windows.MessageBox.Show(
                    "This meeting is encrypted. Please unlock it first so the existing transcript " +
                    "can be preserved when the new recording is added.",
                    "Unlock Required",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var warn = System.Windows.MessageBox.Show(
                "This meeting is encrypted.\n\n" +
                "Adding a new recording will temporarily store the meeting as unencrypted " +
                "while it is being processed. When processing is complete you will be " +
                "prompted to set a new password to re-encrypt the entire meeting.\n\n" +
                "Continue?",
                "Re-record Encrypted Meeting",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (warn != MessageBoxResult.Yes) return;

            // Write decrypted content to DB as plaintext so the processing pipeline can
            // append to real text. encryptAfter=true below will re-prompt for a password
            // once processing finishes.
            var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
            if (meeting is not null)
            {
                meeting.Title            = _meetingVm.Title;
                meeting.Transcript       = _decryptedTranscript;
                meeting.Summary          = _decryptedSummary;
                meeting.MyNotes          = _decryptedNotes;
                meeting.IsEncrypted      = false;
                meeting.EncryptionSalt   = null;
                meeting.EncryptedDataKey = null;
                // Flag it now, before recording even starts — if the app crashes, the user
                // navigates away, or cancels the password prompt after processing, the
                // pending-re-encrypt banner will keep surfacing this on next load instead of
                // silently leaving the meeting as plaintext forever.
                meeting.PendingReEncrypt = true;
                await _db.UpdateMeetingAsync(meeting);

                // Decrypt chat messages in place
                var chatMessages = await _db.GetChatMessagesAsync(_meetingVm.Id);
                foreach (var msg in chatMessages)
                {
                    try
                    {
                        msg.Content = _encryption.DecryptText(msg.Content, _dataKey) ?? string.Empty;
                        await _db.UpdateChatMessageAsync(msg);
                    }
                    catch { }
                }

                _meetingVm.IsEncrypted = false;
                _meetingVm.PendingReEncrypt = true;
                _meetingVm.Transcript  = _decryptedTranscript;
                _meetingVm.Summary     = _decryptedSummary;
                _meetingVm.MyNotes     = _decryptedNotes;
            }
        }

        var mainWindow = Window.GetWindow(this) as MainWindow;
        var (runAI, _) = GetReprocessMode();
        // Re-encrypt automatically after processing when the meeting was already encrypted,
        // or when the user checked Encrypt for a brand-new meeting — EncryptMeetingNowAsync
        // will prompt for a password once processing finishes.
        mainWindow?.ShowRecordingView(_meetingVm, runAI, encryptAfter: encryptAfter);
    }

    private void ReprocessButton_Click(object sender, RoutedEventArgs e)
    {
        MoreButton.IsChecked = false;
        if (_meetingVm is null) return;
        var mainWindow = Window.GetWindow(this) as MainWindow;
        var (runAI, forceTranscribe) = GetReprocessMode();
        mainWindow?.ShowProcessingView(_meetingVm, runAI: runAI, forceTranscribe: forceTranscribe);
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        MoreButton.IsChecked = false;
        if (_meetingVm is null) return;

        var safeName = string.Concat(_meetingVm.Title
            .Split(Path.GetInvalidFileNameChars()))
            .Trim();
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Meeting";

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName    = $"{safeName}_{DateTime.Now:yyyyMMdd}",
            DefaultExt  = ".txt",
            Filter      = "Text file (*.txt)|*.txt|Markdown file (*.md)|*.md|All files (*.*)|*.*",
            Title       = "Export Meeting Notes"
        };

        if (dialog.ShowDialog() != true) return;

        var markdown = Path.GetExtension(dialog.FileName)
            .Equals(".md", StringComparison.OrdinalIgnoreCase);
        // Notes are stored as RTF — export readable plain text, not raw RTF markup
        var plainNotes = MeetingHtmlBuilder.ExtractPlainTextFromRtf(_meetingVm.MyNotes);

        var sb = new StringBuilder();
        if (markdown)
        {
            sb.AppendLine($"# {_meetingVm.Title}");
            sb.AppendLine();
            sb.AppendLine($"**Date:** {_meetingVm.DateDisplay}   **Duration:** {_meetingVm.DurationDisplay}");
            AppendSection("My Notes", plainNotes);
            AppendSection("AI Summary", _meetingVm.Summary);
            AppendSection("Transcript", _meetingVm.Transcript);

            void AppendSection(string heading, string? content)
            {
                if (string.IsNullOrWhiteSpace(content)) return;
                sb.AppendLine();
                sb.AppendLine($"## {heading}");
                sb.AppendLine();
                sb.AppendLine(content);
            }
        }
        else
        {
            sb.AppendLine(_meetingVm.Title);
            sb.AppendLine($"Date: {_meetingVm.DateDisplay}   Duration: {_meetingVm.DurationDisplay}");
            sb.AppendLine(new string('─', 60));
            AppendSection("MY NOTES", plainNotes);
            AppendSection("AI SUMMARY", _meetingVm.Summary);
            AppendSection("TRANSCRIPT", _meetingVm.Transcript);

            void AppendSection(string heading, string? content)
            {
                if (string.IsNullOrWhiteSpace(content)) return;
                sb.AppendLine();
                sb.AppendLine(heading);
                sb.AppendLine(new string('─', 20));
                sb.AppendLine(content);
            }
        }

        await File.WriteAllTextAsync(dialog.FileName, sb.ToString(), Encoding.UTF8);

        // Open the exported file immediately
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dialog.FileName)
        {
            UseShellExecute = true
        });
    }

    private void MyNotes_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNoteChange) return;
        _notesChanged = true;
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    // ── Formatting toolbar ────────────────────────────────────────────
    private void FormatBold_Click(object sender, RoutedEventArgs e)
    {
        EditingCommands.ToggleBold.Execute(null, MyNotesBox);
        MyNotesBox.Focus();
    }

    private void FormatItalic_Click(object sender, RoutedEventArgs e)
    {
        EditingCommands.ToggleItalic.Execute(null, MyNotesBox);
        MyNotesBox.Focus();
    }

    private void FormatUnderline_Click(object sender, RoutedEventArgs e)
    {
        EditingCommands.ToggleUnderline.Execute(null, MyNotesBox);
        MyNotesBox.Focus();
    }

    private void FormatBullets_Click(object sender, RoutedEventArgs e)
    {
        EditingCommands.ToggleBullets.Execute(null, MyNotesBox);
        MyNotesBox.Focus();
    }

    private void FormatNumbered_Click(object sender, RoutedEventArgs e)
    {
        EditingCommands.ToggleNumbering.Execute(null, MyNotesBox);
        MyNotesBox.Focus();
    }

    // ── RTF helpers ───────────────────────────────────────────────────

    /// <summary>Load plain text or RTF into the notes RichTextBox.</summary>
    private void LoadRichText(string? content)
    {
        _suppressNoteChange = true;
        try
        {
            MyNotesBox.Document.Blocks.Clear();
            if (string.IsNullOrEmpty(content)) return;

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            var range = new TextRange(MyNotesBox.Document.ContentStart,
                                      MyNotesBox.Document.ContentEnd);
            // RTF content starts with "{\rtf"
            if (content.TrimStart().StartsWith("{\\rtf", StringComparison.Ordinal))
                range.Load(stream, System.Windows.DataFormats.Rtf);
            else
                range.Text = content;   // plain text from quick notes / old records
        }
        catch
        {
            var range = new TextRange(MyNotesBox.Document.ContentStart,
                                      MyNotesBox.Document.ContentEnd);
            range.Text = content ?? string.Empty;
        }
        finally
        {
            _suppressNoteChange = false;
        }
    }

    /// <summary>Serialize the notes RichTextBox to RTF for storage.</summary>
    private string GetRichText()
    {
        using var stream = new MemoryStream();
        var range = new TextRange(MyNotesBox.Document.ContentStart,
                                  MyNotesBox.Document.ContentEnd);
        range.Save(stream, System.Windows.DataFormats.Rtf);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private void SetupSaveTimer()
    {
        _saveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _saveTimer.Tick += async (_, _) =>
        {
            _saveTimer.Stop();
            await AutoSaveAsync();
        };
    }

    private async Task AutoSaveAsync()
    {
        if (_meetingVm is null || !_notesChanged) return;
        var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
        if (meeting is null) return;
        meeting.Title = _meetingVm.Title;
        var plainNotes = GetRichText();
        if (_meetingVm.IsEncrypted && _dataKey is not null)
        {
            _decryptedNotes = plainNotes;
            meeting.MyNotes = _encryption.EncryptText(plainNotes, _dataKey);
        }
        else
        {
            meeting.MyNotes = plainNotes;
        }
        await _db.UpdateMeetingAsync(meeting);
        _meetingVm.MyNotes = meeting.MyNotes;
        _notesChanged = false;
    }

    // ── Chat ─────────────────────────────────────────────────────────────

    private async void SendChatButton_Click(object sender, RoutedEventArgs e) =>
        await SendChatMessageAsync();

    private async void ChatInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.IsKeyDown(Key.LeftShift))
        {
            e.Handled = true;
            await SendChatMessageAsync();
        }
    }

    private async Task SendChatMessageAsync()
    {
        if (_meetingVm is null || string.IsNullOrWhiteSpace(ChatInputBox.Text)) return;

        // Encrypted meetings require the data key in memory (i.e. the user must have unlocked).
        if (_meetingVm.IsEncrypted && _dataKey is null)
        {
            System.Windows.MessageBox.Show(
                "Unlock the meeting first to use AI chat.",
                "Meeting Locked", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Use decrypted transcript in memory — never send ciphertext to the LLM.
        var transcript = _meetingVm.IsEncrypted
            ? _decryptedTranscript ?? string.Empty
            : _meetingVm.Transcript ?? string.Empty;

        var userMessage = ChatInputBox.Text.Trim();
        ChatInputBox.Text = string.Empty;
        ChatInputBox.IsEnabled = false;

        // Fetch history BEFORE saving the new message so it isn't sent twice.
        // For encrypted meetings, decrypt each message's content for the LLM.
        var rawHistory = await _db.GetChatMessagesAsync(_meetingVm.Id);
        List<(string role, string content)> history;
        if (_meetingVm.IsEncrypted && _dataKey is not null)
        {
            history = [];
            foreach (var m in rawHistory)
            {
                string content;
                try { content = _encryption.DecryptText(m.Content, _dataKey) ?? string.Empty; }
                catch { content = string.Empty; }
                history.Add((m.Role == ChatRole.User ? "user" : "assistant", content));
            }
        }
        else
        {
            history = rawHistory
                .Select(m => (m.Role == ChatRole.User ? "user" : "assistant", m.Content))
                .ToList();
        }

        // Persist user message — encrypted when the meeting is encrypted.
        var userToSave = _meetingVm.IsEncrypted && _dataKey is not null
            ? _encryption.EncryptText(userMessage, _dataKey) ?? userMessage
            : userMessage;
        await _db.AddChatMessageAsync(_meetingVm.Id, ChatRole.User, userToSave);
        AddChatBubble("You", userMessage, isUser: true);

        var responseText = string.Empty;
        var responseBubble = AddChatBubble("AI", "...", isUser: false);

        try
        {
            await foreach (var chunk in _llm.ChatAsync(transcript, history, userMessage))
            {
                responseText += chunk;
                Dispatcher.Invoke(() =>
                {
                    if (responseBubble is TextBlock tb) tb.Text = responseText;
                    ChatScrollViewer.ScrollToBottom();
                });
            }

            // Persist AI response — encrypted when the meeting is encrypted.
            var responseToSave = _meetingVm.IsEncrypted && _dataKey is not null
                ? _encryption.EncryptText(responseText, _dataKey) ?? responseText
                : responseText;
            await _db.AddChatMessageAsync(_meetingVm.Id, ChatRole.Assistant, responseToSave);
        }
        catch (OperationCanceledException)
        {
            if (responseBubble is TextBlock tb && tb.Text == "...") tb.Text = string.Empty;
        }
        catch (Exception ex)
        {
            var error = ex is HttpRequestException
                ? "⚠ Could not reach the AI. Make sure Ollama (or LM Studio) is running and try again."
                : $"⚠ Error: {ex.Message}";
            if (responseBubble is TextBlock tb) tb.Text = error;
        }
        finally
        {
            ChatInputBox.IsEnabled = true;
            ChatInputBox.Focus();
        }
    }

    // ── Re-summarize (encrypted unlocked meetings) ────────────────────────

    private async void ReSummarizeButton_Click(object sender, RoutedEventArgs e) =>
        await ReSummarizeAsync();

    private async Task ReSummarizeAsync()
    {
        if (_meetingVm is null || _dataKey is null || string.IsNullOrWhiteSpace(_decryptedTranscript))
            return;

        MoreButton.IsChecked = false;
        ReSummarizeButton.IsEnabled = false;
        ReSummarizeButton.Content = "Summarizing...";
        SwitchTab("Summary");
        ShowSummary("Generating summary...");

        try
        {
            var accumulated = new System.Text.StringBuilder();
            var summary = await _llm.GenerateSummaryAsync(
                _decryptedTranscript,
                _settings.SummaryPrompt,
                new Progress<string>(chunk =>
                {
                    accumulated.Append(chunk);
                    Dispatcher.Invoke(() => ShowSummary(accumulated.ToString()));
                }));

            var timestamp = DateTime.Now.ToString("M/d/yyyy h:mm:ss tt");
            _decryptedSummary = $"{timestamp}\n\n\n{summary}";

            var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
            if (meeting is not null)
            {
                meeting.Summary = _encryption.EncryptText(_decryptedSummary, _dataKey);
                await _db.UpdateMeetingAsync(meeting);
                _meetingVm.Summary = meeting.Summary;
            }

            ShowSummary(_decryptedSummary);
        }
        catch (Exception ex)
        {
            ShowSummary(ex is HttpRequestException
                ? "⚠ Could not reach the AI. Make sure Ollama (or LM Studio) is running and try again."
                : $"⚠ Summarization failed: {ex.Message}");
        }
        finally
        {
            ReSummarizeButton.IsEnabled = true;
            ReSummarizeButton.Content = "AI Re-summarize";
        }
    }

    /// <summary>
    /// Inserts a blank line between each non-empty line so the read-only TextBox
    /// displays ~5 px of breathing room between transcript / summary segments.
    /// </summary>
    private static string AddLineSpacing(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\n\n", lines);
    }

    // ── Split Meeting ─────────────────────────────────────────────────────

    private async void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingVm is null || string.IsNullOrWhiteSpace(_meetingVm.Transcript)) return;

        var dialog = new SplitMeetingDialog(_meetingVm.Transcript, _meetingVm.Title)
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() != true) return;

        var allLines = _meetingVm.Transcript.Split('\n');
        var idx = dialog.SplitLineIndex;

        var part1 = string.Join('\n', allLines.Take(idx)).TrimEnd();
        var part2 = string.Join('\n', allLines.Skip(idx)).TrimStart();

        // Update current meeting — keep first half, clear stale summary
        var meeting = await _db.GetMeetingAsync(_meetingVm.Id);
        if (meeting is null) return;
        meeting.Transcript = part1;
        meeting.Summary    = null;
        await _db.UpdateMeetingAsync(meeting);

        // Create new meeting in the same folder with the second half
        var newMeeting = await _db.CreateMeetingAsync(_meetingVm.FolderId, dialog.NewTitle);
        newMeeting.Transcript    = part2;
        newMeeting.AudioFilePath = meeting.AudioFilePath;  // shared audio reference
        newMeeting.Status        = MeetingStatus.Ready;
        await _db.UpdateMeetingAsync(newMeeting);

        // Refresh current view
        _meetingVm.Transcript = part1;
        _meetingVm.Summary    = null;
        TranscriptText.Text   = AddLineSpacing(ApplyTimestampFilter(part1));
        ShowSummary(null);

        MeetingSplit?.Invoke(this, newMeeting);

        System.Windows.MessageBox.Show(
            $"\"{dialog.NewTitle}\" has been created in the same folder.\n\nYou can move it to another folder by right-clicking it in the meeting list.\n\nBoth meetings may need AI re-summarized.",
            "Meeting Split Complete", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ── Timestamp toggle ──────────────────────────────────────────────────

    private void ShowTimestamps_Changed(object sender, RoutedEventArgs e)
    {
        if (TranscriptText is null) return; // fires during XAML init before all named elements exist
        _showTimestamps = ShowTimestampsCheck.IsChecked == true;
        var raw = _meetingVm?.IsEncrypted == true ? _decryptedTranscript : _meetingVm?.Transcript;
        TranscriptText.Text = AddLineSpacing(ApplyTimestampFilter(raw));
    }

    [GeneratedRegex(@"^\[[^\]]+\]\s*", RegexOptions.Multiline)]
    private static partial Regex LeadingTimestampRegex();

    private string? ApplyTimestampFilter(string? text)
    {
        if (_showTimestamps || string.IsNullOrEmpty(text)) return text;
        return LeadingTimestampRegex().Replace(text, "");
    }

    private void ChatSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = ChatSearchBox.Text?.Trim();
        foreach (var child in ChatMessages.Children)
        {
            if (child is Border { Child: TextBlock tb } border)
            {
                border.Visibility = string.IsNullOrEmpty(query)
                    || tb.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private UIElement AddChatBubble(string sender, string message, bool isUser)
    {
        var container = new Border
        {
            Margin = new Thickness(0, 0, 0, 12),
            MaxWidth = 440,
            HorizontalAlignment = isUser ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Left,
            CornerRadius = new CornerRadius(16, 16, isUser ? 4 : 16, isUser ? 16 : 4),
            Padding = new Thickness(14, 10, 14, 10)
        };
        container.SetResourceReference(Border.BackgroundProperty, isUser ? "AccentBrush" : "SoftBrush");

        var textBlock = new TextBlock
        {
            Text = message,
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, isUser ? "OnAccentBrush" : "TextPrimaryBrush");

        container.Child = textBlock;
        ChatMessages.Children.Add(container);
        ChatScrollViewer.ScrollToBottom();
        return textBlock;
    }
}
