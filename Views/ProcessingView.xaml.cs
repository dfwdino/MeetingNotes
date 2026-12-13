using MeetingNotes.Models;
using MeetingNotes.Services;
using MeetingNotes.ViewModels;
using System.Windows.Controls;

namespace MeetingNotes.Views;

public partial class ProcessingView : Page
{
    private readonly ProcessingViewModel _vm;

    public event EventHandler<Meeting>? ProcessingComplete;

    public ProcessingView(ProcessingViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
    }

    private MeetingNotes.Models.Meeting? _currentMeeting;

    private bool _appendTranscript;
    private bool _runAI = true;
    private bool _forceTranscribe;

    public async void StartProcessing(int meetingId, bool appendTranscript = false, bool runAI = true, bool forceTranscribe = false)
    {
        _appendTranscript = appendTranscript;
        _runAI = runAI;
        _forceTranscribe = forceTranscribe;

        var db = App.GetService<DatabaseService>();
        _currentMeeting = await db.GetMeetingAsync(meetingId);
        if (_currentMeeting is null) return;

        _vm.SegmentTranscribed += (_, line) =>
            Dispatcher.Invoke(() => LivePreviewText.Text = line + "\n" + LivePreviewText.Text);

        _vm.StepChanged   += (_, step) => Dispatcher.Invoke(() => UpdateStepUI(step));
        _vm.StatusChanged += (_, msg)  => Dispatcher.Invoke(() => StatusText.Text = msg);
        _vm.TranscriptionProgressUpdated += args =>
            Dispatcher.Invoke(() =>
            {
                TranscribeProgressBar.Visibility = System.Windows.Visibility.Visible;
                TranscribeEtaText.Visibility     = System.Windows.Visibility.Visible;
                TranscribeProgressBar.Value      = args.progress;
                TranscribeEtaText.Text           = args.eta;
            });
        _vm.ProcessingComplete    += (_, m)   => ProcessingComplete?.Invoke(this, m);
        _vm.ErrorOccurred         += (_, err) => Dispatcher.Invoke(() => ShowError(err.message));
        _vm.WhisperSetupRequired  += (_, m)   => Dispatcher.Invoke(() => HandleWhisperSetup(m));
        // Blocking dialog so the user sees this before ProcessingComplete (raised right
        // after) navigates away from this page.
        _vm.SummaryWarning        += (_, msg) => Dispatcher.Invoke(() =>
            System.Windows.MessageBox.Show(msg, "AI Summary Skipped",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning));

        await _vm.ProcessMeetingAsync(_currentMeeting, _appendTranscript, _runAI, _forceTranscribe);
    }

    private void ShowError(string message)
    {
        ErrorText.Text        = message;
        ErrorPanel.Visibility = System.Windows.Visibility.Visible;
    }

    private async void HandleWhisperSetup(Meeting meeting)
    {
        // Delete the bad model file so SetupView re-downloads it fresh
        var settings = App.GetService<AppSettings>();
        var modelPath = System.IO.Path.Combine(
            settings.WhisperCacheFolder,
            $"ggml-{settings.WhisperModel.ToLower()}.bin");
        try { System.IO.File.Delete(modelPath); } catch { }

        var setup = App.GetService<SetupView>();
        if (setup.ShowDialog() != true)
        {
            ShowError("Whisper model is required for transcription. Download it from Settings.");
            return;
        }

        // Model re-downloaded — retry processing automatically with the original flags
        // (defaults would silently re-enable AI on a Transcription Only run)
        ErrorPanel.Visibility = System.Windows.Visibility.Collapsed;
        LivePreviewText.Text  = string.Empty;
        await _vm.ProcessMeetingAsync(meeting, _appendTranscript, _runAI, _forceTranscribe);
    }

    private async void RetryButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_currentMeeting is null) return;
        ErrorPanel.Visibility = System.Windows.Visibility.Collapsed;
        LivePreviewText.Text  = string.Empty;
        // Retry with the original flags — defaults would re-enable AI on a Transcription Only run
        await _vm.ProcessMeetingAsync(_currentMeeting, _appendTranscript, _runAI, _forceTranscribe);
    }

    private void UpdateStepUI(string step)
    {
        switch (step)
        {
            case "saving-audio":
                Activate(Step0Dot, Step0Icon, SaveAudioStatusText);
                if (!string.IsNullOrEmpty(_vm.AudioFileName))
                {
                    AudioFileIdText.Text = $"File: {_vm.AudioFileName}";
                    AudioFileIdText.Visibility = System.Windows.Visibility.Visible;
                }
                break;
            case "audio-saved":
                Finish(Step0Check, SaveAudioStatusText, "Done");
                break;
            case "transcribing":
                Activate(Step1Dot, Step1Icon, TranscribeStatusText);
                break;
            case "transcribed":
                TranscribeProgressBar.Visibility = System.Windows.Visibility.Collapsed;
                TranscribeEtaText.Visibility     = System.Windows.Visibility.Collapsed;
                Finish(Step1Check, TranscribeStatusText, "Done");
                break;
            case "summarizing":
                Activate(Step2Dot, Step2Icon, SummarizeStatusText);
                break;
            case "summarized":
                Finish(Step2Check, SummarizeStatusText, "Done");
                break;
            case "summarize-skipped":
                Finish(Step2Check, SummarizeStatusText, "Skipped", "TextSecondaryBrush");
                break;
        }
    }

    private static void Activate(Border dot, TextBlock number, TextBlock status)
    {
        dot.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        number.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
        status.Text = "In progress...";
        status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
    }

    private static void Finish(TextBlock check, TextBlock status, string text, string brush = "ReadyTextBrush")
    {
        check.Visibility = System.Windows.Visibility.Visible;
        status.Text = text;
        status.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }
}
