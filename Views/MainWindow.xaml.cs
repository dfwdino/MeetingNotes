using MeetingNotes.Models;
using MeetingNotes.ViewModels;
using System.Windows;
using System.Windows.Input;

namespace MeetingNotes.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _searchVisible;

    // The menu width is remembered across hide/show, and the folder row height across
    // minimize/maximize, so a user-dragged size is restored rather than reset.
    private GridLength _sidebarColumnWidth = new(320);
    private double _foldersHeight = 300;
    private bool _foldersMinimized;
    private bool _meetingsMinimized;
    private bool _rowsEven;
    private string _folderNameBeforeEdit = string.Empty;

    // Meetings currently being processed in the background, keyed by meeting ID. Lets the
    // user navigate away and back without losing progress or restarting the run — clicking
    // back into a meeting that's still processing re-shows this same live page instead of a
    // blank detail view, and starting a new run for an already-processing meeting is blocked.
    private readonly Dictionary<int, ProcessingView> _activeProcessing = [];

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        FolderList.ItemsSource = _vm.Folders;
        MeetingList.ItemsSource = _vm.Meetings;
        Loaded += OnLoaded;

        // Append version from <Version> in .csproj to the title bar (strip +git-hash suffix)
        var rawVer = (System.Reflection.Assembly
            .GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)
            ?.InformationalVersion ?? string.Empty;
        var ver = rawVer.Contains('+') ? rawVer[..rawVer.IndexOf('+')] : rawVer;
        if (!string.IsNullOrEmpty(ver))
            Title = $"Meeting Notes  v{ver}";
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _vm.LoadAsync();
        FolderList.ItemsSource = _vm.Folders;
        MeetingList.ItemsSource = _vm.Meetings;
        UpdateFolderTitle();
        await RefreshTrashCountAsync();
        // Show New button only when a folder is selected (set by LoadAsync → SelectFolderAsync)
        NewMeetingButton.Visibility = _vm.SelectedFolder is not null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsRecordingActive() =>
        App.GetService<Services.AudioCaptureService>().IsRecording;

    // Cursor + tooltip feedback for actions blocked while a recording is active.
    // Evaluated on every hover so no recording start/stop event wiring is needed.
    private const string RecordingBlockedTip =
        "Not available while recording.\nStop the recording first.";
    private readonly Dictionary<FrameworkElement, object?> _preRecordingToolTips = [];

    private void BlockedNav_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement fe)
            ApplyBlockedState(fe, System.Windows.Input.Cursors.Hand);
    }

    private void BlockedButton_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement fe)
            ApplyBlockedState(fe, null);
    }

    private void ApplyBlockedState(FrameworkElement fe, System.Windows.Input.Cursor? normalCursor)
    {
        if (IsRecordingActive())
        {
            fe.Cursor = System.Windows.Input.Cursors.No;
            if (fe.ToolTip as string != RecordingBlockedTip)
            {
                _preRecordingToolTips[fe] = fe.ToolTip; // remember the element's own tooltip (if any)
                fe.ToolTip = RecordingBlockedTip;
                System.Windows.Controls.ToolTipService.SetInitialShowDelay(fe, 200);
            }
        }
        else
        {
            fe.Cursor = normalCursor;
            if (fe.ToolTip as string == RecordingBlockedTip)
            {
                _preRecordingToolTips.Remove(fe, out var original);
                fe.ToolTip = original;
                fe.ClearValue(System.Windows.Controls.ToolTipService.InitialShowDelayProperty);
            }
        }
    }

    private async void FolderItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (IsRecordingActive()) return; // don't navigate away during recording

        if (sender is System.Windows.Controls.Border border &&
            border.Tag is FolderViewModel folder)
        {
            await _vm.SelectFolderAsync(folder);
            MeetingList.ItemsSource = _vm.Meetings;
            NewMeetingButton.Visibility = Visibility.Visible;
            UpdateFolderTitle();
            ShowEmptyState();
            ShowMeetingsRow();
        }
    }

    private async void AllMeetings_Click(object sender, MouseButtonEventArgs e)
    {
        if (IsRecordingActive()) return;
        FolderTitleText.Text = "All Meetings";
        NewMeetingButton.Visibility = Visibility.Collapsed;
        await _vm.LoadAllMeetingsAsync();
        MeetingList.ItemsSource = _vm.Meetings;
        ShowEmptyState();
        ShowMeetingsRow();
    }

    private async void Trash_Click(object sender, RoutedEventArgs e)
    {
        if (IsRecordingActive()) return;
        foreach (var f in _vm.Folders) f.IsSelected = false;
        FolderTitleText.Text = "Trash";
        NewMeetingButton.Visibility = Visibility.Collapsed;
        await _vm.LoadTrashAsync();
        MeetingList.ItemsSource = _vm.Meetings;
        ShowEmptyState();
        ShowMeetingsRow();
    }

    private async void HideFromTrash_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is MeetingViewModel meeting)
        {
            await _vm.HideFromTrashAsync(meeting);
            MeetingList.ItemsSource = _vm.Meetings;
            await RefreshTrashCountAsync();
            ShowEmptyState();
        }
    }

    private async void RestoreMeeting_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is MeetingViewModel meeting)
        {
            var result = System.Windows.MessageBox.Show(
                $"Restore \"{meeting.Title}\"?\n\nOnly the notes, transcript, and AI summary will be restored.\nThe original audio recording was permanently deleted and cannot be recovered.",
                "Restore Meeting",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                await _vm.RestoreMeetingAsync(meeting);
                MeetingList.ItemsSource = _vm.Meetings;
                await RefreshTrashCountAsync();
                ShowEmptyState();
            }
        }
    }

    private void MeetingItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (IsRecordingActive()) return; // don't navigate away during recording

        if (sender is System.Windows.Controls.Border border &&
            border.Tag is MeetingViewModel meeting)
        {
            _vm.SelectMeeting(meeting);

            // Still processing in the background — show its live progress instead of a
            // static detail view with no indication anything is happening.
            if (_activeProcessing.TryGetValue(meeting.Id, out var processingPage))
            {
                EmptyState.Visibility = Visibility.Collapsed;
                ContentFrame.Visibility = Visibility.Visible;
                ContentFrame.Navigate(processingPage);
                return;
            }

            ShowMeetingDetail(meeting);
        }
    }

    private async void NewFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NewFolderDialog { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        if (IsRecordingActive())
        {
            // During recording: add to list but don't switch — switching replaces Meetings
            // and SelectedFolder, which breaks OnRecordingStopped's meeting lookup.
            await _vm.CreateFolderAsync(dialog.FolderName);
            return;
        }

        await _vm.AddFolderAsync(dialog.FolderName);
        FolderList.ItemsSource = _vm.Folders;
        MeetingList.ItemsSource = _vm.Meetings;
        NewMeetingButton.Visibility = Visibility.Visible;
        UpdateFolderTitle();
        ShowEmptyState();
    }

    private async void NewMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRecordingActive())
        {
            System.Windows.MessageBox.Show(
                "A recording is in progress.\n\nPlease stop the recording before creating a new meeting.",
                "Recording in Progress",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        if (_vm.SelectedFolder is null)
        {
            System.Windows.MessageBox.Show("Please select a folder first.", "No folder selected",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }
        await _vm.AddMeetingAsync();
        MeetingList.ItemsSource = _vm.Meetings;
        if (_vm.SelectedMeeting is not null)
            ShowMeetingDetail(_vm.SelectedMeeting);
    }

    private async void DeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn &&
            btn.Tag is FolderViewModel folder)
        {
            var result = System.Windows.MessageBox.Show(
                $"Delete folder \"{folder.Name}\" and all its meetings?\nThis cannot be undone.",
                "Delete Folder",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                await _vm.DeleteFolderAsync(folder);
                FolderList.ItemsSource = _vm.Folders;
                MeetingList.ItemsSource = _vm.Meetings;
                NewMeetingButton.Visibility = Visibility.Collapsed;
                await RefreshTrashCountAsync();
                ShowEmptyState();
            }
        }
    }

    private async void EditMeeting_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not MeetingViewModel meeting) return;

        var dialog = new RenameMeetingDialog(meeting.Title) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.NewTitle)) return;

        meeting.Title = dialog.NewTitle;
        var db = App.GetService<Services.DatabaseService>();
        var record = await db.GetMeetingAsync(meeting.Id);
        if (record is not null)
        {
            record.Title = dialog.NewTitle;
            await db.UpdateMeetingAsync(record);
        }

        // Refresh the detail view header if this meeting is open.
        // Skip during recording — navigating away from RecordingView triggers
        // Page_Unloaded which stops the audio capture as a safety net.
        if (_vm.SelectedMeeting?.Id == meeting.Id && !IsRecordingActive())
            ShowMeetingDetail(meeting);
    }

    private async void DeleteMeeting_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // prevent triggering MeetingItem_Click
        if (IsRecordingActive()) return;
        if (sender is System.Windows.Controls.Button btn &&
            btn.Tag is MeetingViewModel meeting)
        {
            var result = System.Windows.MessageBox.Show(
                $"Delete \"{meeting.Title}\"?\n\nThe audio file will be permanently deleted and cannot be recovered.\nNotes, transcript, and AI summary will be kept in Trash and can be restored at any time.",
                "Delete Meeting",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                await _vm.DeleteMeetingAsync(meeting);
                MeetingList.ItemsSource = _vm.Meetings;
                await RefreshTrashCountAsync();
                ShowEmptyState();
            }
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        // Block settings navigation during an active recording
        var audio = App.GetService<Services.AudioCaptureService>();
        if (audio.IsRecording)
        {
            System.Windows.MessageBox.Show(
                "A recording is in progress.\n\nPlease stop the recording before opening Settings.",
                "Recording in Progress",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        var page = App.GetService<SettingsView>();
        ContentFrame.Navigate(page);
        EmptyState.Visibility = Visibility.Collapsed;
        ContentFrame.Visibility = Visibility.Visible;
    }

    // ── Search toggle ─────────────────────────────────────────────────
    private void SearchToggle_Click(object sender, RoutedEventArgs e)
    {
        _searchVisible = !_searchVisible;
        SearchRow.Visibility = _searchVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_searchVisible)
            SearchBox.Focus();
        else
        {
            SearchBox.Text = string.Empty;
            MeetingList.ItemsSource = _vm.Meetings;
        }
    }

    // Debounce so we hit the DB once per pause in typing, not once per keystroke.
    private System.Windows.Threading.DispatcherTimer? _searchTimer;

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_searchTimer is null)
        {
            _searchTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _searchTimer.Tick += async (_, _) =>
            {
                _searchTimer.Stop();
                await RunSearchAsync();
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>
    /// Searches title, transcript, summary, and notes across ALL folders.
    /// Empty query restores the current folder's meeting list.
    /// </summary>
    private async Task RunSearchAsync()
    {
        var query = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            MeetingList.ItemsSource = _vm.Meetings;
            return;
        }

        var results = await App.GetService<Services.DatabaseService>().SearchMeetingsAsync(query);
        // The user may have kept typing while the query ran — drop stale results.
        if (SearchBox.Text.Trim() != query) return;
        MeetingList.ItemsSource = results.Select(m => new MeetingViewModel(m)).ToList();
    }

    // ── Folder rename ──────────────────────────────────────────────────
    private void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is FolderViewModel folder)
        {
            _folderNameBeforeEdit = folder.Name;
            folder.IsEditing = true;
        }
    }

    private void FolderNameBox_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb && (bool)e.NewValue)
        {
            tb.Focus();
            tb.SelectAll();
        }
    }

    private async void FolderNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb && tb.Tag is FolderViewModel folder)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                e.Handled = true;
                await _vm.RenameFolderAsync(folder, tb.Text);
                if (_vm.SelectedFolder?.Id == folder.Id)
                    UpdateFolderTitle();
            }
            else if (e.Key == System.Windows.Input.Key.Escape)
            {
                folder.Name = _folderNameBeforeEdit;
                folder.IsEditing = false;
            }
        }
    }

    private void FolderNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb && tb.Tag is FolderViewModel folder && folder.IsEditing)
        {
            folder.Name = _folderNameBeforeEdit;
            folder.IsEditing = false;
        }
    }

    // ── Move meeting ───────────────────────────────────────────────────
    private void MoveMeeting_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsRecordingActive()) return;
        if (sender is not System.Windows.Controls.Button btn ||
            btn.Tag is not MeetingViewModel meeting) return;

        var menu = new System.Windows.Controls.ContextMenu();
        foreach (var folder in _vm.Folders.Where(f => f.Id != _vm.SelectedFolder?.Id))
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = folder.Name,
                Tag    = (meeting, folder)
            };
            item.Click += async (_, _) =>
            {
                var (m, f) = ((MeetingViewModel, FolderViewModel))item.Tag!;
                await _vm.MoveMeetingAsync(m, f.Id);
                MeetingList.ItemsSource = _vm.Meetings;
                ShowEmptyState();
            };
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem
                { Header = "(No other folders)", IsEnabled = false });
        }

        menu.PlacementTarget = btn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private MeetingDetailView ShowMeetingDetail(MeetingViewModel meeting)
    {
        EmptyState.Visibility = Visibility.Collapsed;
        ContentFrame.Visibility = Visibility.Visible;
        var page = App.GetService<MeetingDetailView>();
        page.MeetingSplit += OnMeetingSplit;
        page.LoadMeeting(meeting);
        ContentFrame.Navigate(page);
        return page;
    }

    private void OnMeetingSplit(object? sender, Meeting newMeeting)
    {
        Dispatcher.Invoke(() =>
        {
            var vm = new MeetingViewModel(newMeeting);
            _vm.Meetings.Insert(0, vm);
            if (_vm.SelectedFolder is not null)
                _vm.SelectedFolder.MeetingCount++;
            MeetingList.ItemsSource = _vm.Meetings;
        });
    }

    public RecordingView ShowRecordingView(MeetingViewModel meeting, bool runAI = true, bool encryptAfter = false)
    {
        EmptyState.Visibility = Visibility.Collapsed;
        ContentFrame.Visibility = Visibility.Visible;
        var page = App.GetService<RecordingView>();
        page.SetMeeting(meeting, _vm.SelectedFolder?.Name ?? string.Empty, runAI, encryptAfter);
        page.RecordingStopped += OnRecordingStopped;
        ContentFrame.Navigate(page);
        return page;
    }

    public void ShowProcessingView(MeetingViewModel meetingVm, bool appendTranscript = false,
        bool runAI = true, bool encryptAfter = false, bool forceTranscribe = false)
    {
        EmptyState.Visibility = Visibility.Collapsed;
        ContentFrame.Visibility = Visibility.Visible;

        // This meeting is already processing in the background (user navigated away and
        // came back, or clicked Reprocess again) — show the same live run instead of
        // starting a second one, which would race the first for the same audio file.
        if (_activeProcessing.TryGetValue(meetingVm.Id, out var existingPage))
        {
            ContentFrame.Navigate(existingPage);
            return;
        }

        var page = App.GetService<ProcessingView>();
        _activeProcessing[meetingVm.Id] = page;
        page.ProcessingComplete += (_, meeting) =>
        {
            _activeProcessing.Remove(meeting.Id);
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await _vm.RefreshMeetingAsync(meeting.Id);
                    await RunSearchAsync();   // search results, or the folder's list
                    // The list may show another folder by now, or the meeting was opened from
                    // search results - whoever is watching still gets the finished meeting.
                    var vm = _vm.Meetings.FirstOrDefault(m => m.Id == meeting.Id) ?? meetingVm;
                    vm.Status = meeting.Status;
                    vm.DurationDisplay = meeting.DurationDisplay;

                    // Only jump the user over to the finished meeting if they're still
                    // watching this exact processing run. If they navigated elsewhere while it
                    // finished in the background, leave them where they are — the meeting list
                    // now reflects the Ready status and they can open it when they choose to.
                    if (ContentFrame.IsVisible && ReferenceEquals(ContentFrame.Content, page))
                    {
                        var detailPage = ShowMeetingDetail(vm);
                        if (encryptAfter)
                            await detailPage.EncryptMeetingNowAsync(skipConfirm: true);
                    }
                }
                catch (Exception ex)
                {
                    await App.GetService<Services.IAppLogger>().ErrorAsync(
                        $"Could not show the finished meeting {meeting.Id}.", ex, nameof(MainWindow));
                }
            });
        };
        meetingVm.Status = MeetingStatus.Processing;
        page.StartProcessing(meetingVm.Id, appendTranscript, runAI, forceTranscribe);
        ContentFrame.Navigate(page);
    }

    private async void OnRecordingStopped(object? sender, (int meetingId, bool runAI, bool encryptAfter) args)
    {
        // Only append when the existing transcript is real plaintext — not ciphertext from an
        // encrypted meeting (which would corrupt the transcript if appended to). Checked
        // against the DB row because list VMs don't carry the transcript column.
        var meeting = await App.GetService<Services.DatabaseService>().GetMeetingAsync(args.meetingId);
        if (meeting is null) return;

        // Not necessarily in the visible list: a meeting opened from search results can be
        // recorded too, and must still move on to processing.
        var vm = _vm.Meetings.FirstOrDefault(m => m.Id == args.meetingId)
            ?? (_vm.SelectedMeeting is { } selected && selected.Id == args.meetingId
                ? selected : new MeetingViewModel(meeting));
        bool append = !string.IsNullOrWhiteSpace(meeting.Transcript)
            && !meeting.IsEncrypted;
        ShowProcessingView(vm, append, args.runAI, args.encryptAfter);
    }

    // ── Left column: folders row over meetings row ──────────────────────
    private void CollapseSidebarButton_Click(object sender, RoutedEventArgs e)
        => SetSidebarCollapsed(true);

    private void ExpandSidebarButton_Click(object sender, RoutedEventArgs e)
        => SetSidebarCollapsed(false);

    private void SetSidebarCollapsed(bool collapse)
    {
        if (collapse && SideColumn.Width.IsAbsolute)
            _sidebarColumnWidth = SideColumn.Width;
        SideColumn.MinWidth = collapse ? 0 : 240;
        SideColumn.Width = collapse ? new GridLength(34) : _sidebarColumnWidth;
        SideSplitterColumn.Width = new GridLength(collapse ? 6 : 10);
        SidebarSplitter.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        SidebarContent.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        SidebarCollapsedStrip.Visibility = collapse ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Minimizes the folders and opens the meetings, after a folder is picked.</summary>
    private void ShowMeetingsRow() => SetRows(foldersMinimized: true, meetingsMinimized: false);

    private void FoldersMinButton_Click(object sender, RoutedEventArgs e) =>
        SetRows(!_foldersMinimized, _foldersMinimized && _meetingsMinimized);

    private void MeetingsMinButton_Click(object sender, RoutedEventArgs e) =>
        SetRows(_meetingsMinimized && _foldersMinimized, !_meetingsMinimized);

    // Maximize gives one row the whole column; pressing it again makes the rows even
    private void FoldersMaxButton_Click(object sender, RoutedEventArgs e)
    {
        if (_meetingsMinimized) SetRows(false, false, even: true);
        else SetRows(false, true);
    }

    private void MeetingsMaxButton_Click(object sender, RoutedEventArgs e)
    {
        if (_foldersMinimized) SetRows(false, false, even: true);
        else SetRows(true, false);
    }

    private void RowSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        KeepDraggedRowHeight();

    private void RowSplitter_KeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down) KeepDraggedRowHeight();
    }

    private void KeepDraggedRowHeight()
    {
        _foldersHeight = FoldersRow.ActualHeight;
        _rowsEven = false;
        ApplyRows();
    }

    private void SidebarContent_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyRows();

    /// <summary>At least one row always stays open.</summary>
    private void SetRows(bool foldersMinimized, bool meetingsMinimized, bool even = false)
    {
        _foldersMinimized = foldersMinimized;
        _meetingsMinimized = meetingsMinimized && !foldersMinimized;
        _rowsEven = even;
        ApplyRows();
    }

    private void ApplyRows()
    {
        var star = new GridLength(1, GridUnitType.Star);
        bool bothOpen = !_foldersMinimized && !_meetingsMinimized;

        // The meetings row (150) and the bar under it always keep room on a short window
        var tallestFolders = Math.Max(90, SidebarContent.ActualHeight - 220);

        FoldersRow.MinHeight = _foldersMinimized ? 0 : 90;
        MeetingsRow.MinHeight = _meetingsMinimized ? 0 : 150;
        FoldersRow.Height = _foldersMinimized ? GridLength.Auto
            : _meetingsMinimized || _rowsEven ? star
            : new GridLength(Math.Clamp(_foldersHeight, 90, tallestFolders));
        MeetingsRow.Height = _meetingsMinimized ? GridLength.Auto : star;

        FoldersBody.Visibility = _foldersMinimized ? Visibility.Collapsed : Visibility.Visible;
        MeetingsBody.Visibility = _meetingsMinimized ? Visibility.Collapsed : Visibility.Visible;
        RowSplitter.Visibility = bothOpen ? Visibility.Visible : Visibility.Hidden;

        DescribeRowButtons(FoldersMinButton, FoldersMinIcon, FoldersMaxButton, "folders",
            _foldersMinimized, _meetingsMinimized);
        DescribeRowButtons(MeetingsMinButton, MeetingsMinIcon, MeetingsMaxButton, "meetings",
            _meetingsMinimized, _foldersMinimized);
    }

    private void DescribeRowButtons(System.Windows.Controls.Button minButton, System.Windows.Shapes.Path minIcon,
        System.Windows.Controls.Button maxButton, string name, bool minimized, bool otherMinimized)
    {
        minIcon.Data = (System.Windows.Media.Geometry)FindResource(minimized ? "IconChevronRight" : "IconChevronDown");
        Describe(minButton, minimized ? $"Show {name}" : $"Minimize {name}");
        Describe(maxButton, otherMinimized ? "Make rows even" : $"Maximize {name}");

        static void Describe(System.Windows.Controls.Button button, string text)
        {
            button.ToolTip = text;
            System.Windows.Automation.AutomationProperties.SetName(button, text);
        }
    }

    private void ShowEmptyState()
    {
        EmptyState.Visibility = Visibility.Visible;
        ContentFrame.Visibility = Visibility.Collapsed;
    }

    /// <summary>Called by SettingsView Cancel when there's no Frame back-history.</summary>
    internal void GoBackFromSettings() => ShowEmptyState();

    private async Task RefreshTrashCountAsync()
    {
        int count = await App.GetService<Services.DatabaseService>().GetTrashCountAsync();
        TrashCountText.Text = count.ToString();
        TrashCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Called by the App Watcher toast when the user clicks "Record".
    /// Brings the window forward, picks a folder if needed, creates a meeting,
    /// and navigates straight to the recording view.
    /// </summary>
    public async Task StartRecordingForWatcher(string appName)
    {
        Show();
        Activate();

        if (IsRecordingActive()) return;

        // Ensure a folder is selected
        if (_vm.SelectedFolder is null && _vm.Folders.Count > 0)
        {
            await _vm.SelectFolderAsync(_vm.Folders[0]);
            MeetingList.ItemsSource = _vm.Meetings;
            NewMeetingButton.Visibility = Visibility.Visible;
            UpdateFolderTitle();
        }

        if (_vm.SelectedFolder is null) return;

        await _vm.AddMeetingAsync();
        MeetingList.ItemsSource = _vm.Meetings;

        if (_vm.SelectedMeeting is not null)
        {
            var settings = App.GetService<Models.AppSettings>();
            ShowRecordingView(_vm.SelectedMeeting, settings.RunAiByDefault,
                encryptAfter: settings.EncryptMeetingByDefault);
        }
    }

    private void UpdateFolderTitle()
    {
        FolderTitleText.Text = _vm.SelectedFolder?.Name ?? "All Meetings";
    }

    // ── Global record hotkey (Ctrl+Alt+R) ──────────────────────────────
    private const int RecordHotkeyId = 0x4D4E; // "MN"
    private const int WmHotkey = 0x0312;
    private System.Windows.Interop.HwndSource? _hwndSource;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var settings = App.GetService<Models.AppSettings>();
        if (!settings.GlobalRecordHotkeyEnabled) return;

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        _hwndSource = System.Windows.Interop.HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(HotkeyHook);

        const uint modAlt = 0x0001, modControl = 0x0002;
        const uint vkR = 0x52;
        if (!RegisterHotKey(handle, RecordHotkeyId, modControl | modAlt, vkR))
            _ = App.GetService<Services.IAppLogger>().WarnAsync(
                "Could not register Ctrl+Alt+R global hotkey — another app already uses it.",
                nameof(MainWindow));
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == RecordHotkeyId)
        {
            handled = true;
            _ = Dispatcher.InvokeAsync(ToggleRecordingFromHotkeyAsync);
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Ctrl+Alt+R: stops the active recording, or starts a new meeting recording
    /// in the selected (or first) folder — works even when minimized to tray.
    /// </summary>
    private async Task ToggleRecordingFromHotkeyAsync()
    {
        if (IsRecordingActive())
        {
            if (ContentFrame.Content is RecordingView recordingView)
                await recordingView.StopRecordingExternallyAsync();
            return;
        }

        Show();
        Activate();

        if (_vm.SelectedFolder is null && _vm.Folders.Count > 0)
        {
            await _vm.SelectFolderAsync(_vm.Folders[0]);
            MeetingList.ItemsSource = _vm.Meetings;
            NewMeetingButton.Visibility = Visibility.Visible;
            UpdateFolderTitle();
        }
        if (_vm.SelectedFolder is null) return;

        await _vm.AddMeetingAsync();
        MeetingList.ItemsSource = _vm.Meetings;
        if (_vm.SelectedMeeting is null) return;

        var settings = App.GetService<Models.AppSettings>();
        var page = ShowRecordingView(_vm.SelectedMeeting, settings.RunAiByDefault,
            encryptAfter: settings.EncryptMeetingByDefault);
        await page.StartImmediatelyAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hwndSource is not null)
        {
            UnregisterHotKey(new System.Windows.Interop.WindowInteropHelper(this).Handle, RecordHotkeyId);
            _hwndSource.RemoveHook(HotkeyHook);
            _hwndSource = null;
        }
        base.OnClosed(e);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        var settings = App.GetService<Models.AppSettings>();
        if (settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            App.TrayIcon?.ShowBalloonTip(2000, "Meeting Notes",
                "App is still running in the tray.", System.Windows.Forms.ToolTipIcon.Info);
        }
        else
        {
            base.OnClosing(e);
        }
    }
}
