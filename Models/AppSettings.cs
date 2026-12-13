using System.IO;
namespace MeetingNotes.Models;

public class AppSettings
{
    public int Id { get; set; }

    // Whisper
    public string WhisperModel { get; set; } = "Base";
    public string WhisperCacheFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "whisper.net");
    public int TranscriptionChunkSeconds { get; set; } = 60;
    /// <summary>
    /// Beam search width passed to Whisper. 1 = greedy (fastest); 8 = most accurate.
    /// Higher values improve accuracy for accented or non-native speech at the cost of
    /// slightly longer transcription time.
    /// </summary>
    public int WhisperBeamSize { get; set; } = 8;
    /// <summary>
    /// Optional seed text shown to Whisper before it processes each audio file.
    /// Whisper mimics the prompt's style (punctuated prose → punctuated transcript) and
    /// biases output toward its vocabulary. Per-meeting names/terms
    /// (<see cref="Meeting.WhisperPromptTerms"/>) are appended to this at transcription
    /// time. Whisper only keeps the last ~224 tokens of the combined prompt.
    /// </summary>
    public string WhisperInitialPrompt { get; set; } =
        "This is the transcript of a professional business meeting with multiple speakers " +
        "from different countries and backgrounds. The conversation is in clear, standard " +
        "English with proper punctuation. Topics include the agenda, project updates, action " +
        "items, deadlines, budgets, and decisions. Speakers refer to each other by name and " +
        "occasionally mention companies, products, and technical terms.";

    // AI Provider
    public string LlmProvider { get; set; } = "Ollama"; // "Ollama" or "LmStudio"

    // Ollama
    public string OllamaServerUrl { get; set; } = "http://localhost:11434";
    public string OllamaDefaultModel { get; set; } = "llama3.2:3b";
    // LM Studio
    public string LmStudioServerUrl { get; set; } = "http://localhost:1234";
    public string LmStudioDefaultModel { get; set; } = string.Empty;
    public string LmStudioApiKey { get; set; } = string.Empty;

    public string SummaryPrompt { get; set; } =
        "You are a meeting assistant. Based on the following transcript, provide:\n" +
        "1. A brief overview (2-3 sentences)\n" +
        "2. Action items (who does what)\n" +
        "3. Key decisions made\n" +
        "4. Follow-up items\n\n" +
        "5. How was everones attitude.\n\n" +
        "Be concise and specific. Use the actual names from the transcript.\n\nTranscript:\n";

    // Storage — defaults to %LOCALAPPDATA%\MeetingNotes so MSIX installs can write here
    public string RecordingsFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingNotes", "Data", "Audio");
    public string DatabaseFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingNotes", "Data", "DB");

    // Recording
    public string AudioFormat { get; set; } = "MP3";
    public int Mp3Bitrate { get; set; } = 64;
    public bool DeleteAudioAfterTranscription { get; set; } = false;
    public bool RunAiByDefault { get; set; } = false;
    public bool EncryptMeetingByDefault { get; set; } = false;
    public bool AutoStopOnSilenceEnabled { get; set; } = false;
    public int AutoStopSilenceMinutes { get; set; } = 5;
    /// <summary>WASAPI device ID for loopback capture. Empty = system default output device.</summary>
    public string LoopbackDeviceId { get; set; } = string.Empty;
    /// <summary>WASAPI device ID for microphone. Empty = system default recording device.</summary>
    public string MicDeviceId { get; set; } = string.Empty;

    // Meetings
    public string DefaultMeetingTitle { get; set; } = "Meeting";

    // General
    /// <summary>
    /// Registers Ctrl+Alt+R as a system-wide hotkey that starts a new recording
    /// (in the selected folder) or stops the active one. Off by default so the
    /// app never grabs a hotkey another program may use. Takes effect on next app start.
    /// </summary>
    public bool GlobalRecordHotkeyEnabled { get; set; } = false;
    public string Theme { get; set; } = "Dark";
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool ShowTrayTimer { get; set; } = true;
    /// <summary>Zoom (percent) for notes, transcript, summary and chat answers on the meeting page.</summary>
    public int ContentTextScale { get; set; } = 100;

    // App Watcher
    public bool AppWatcherEnabled { get; set; } = false;
    /// <summary>Comma-separated list of process names (partial match) to watch.</summary>
    public string WatchedApps { get; set; } = string.Empty;

    // Logging
    public bool LogToDatabase { get; set; } = true;
    public bool LogToFile { get; set; } = false;
    /// <summary>
    /// Where log files are written. Relative paths are appended to the app directory.
    /// Absolute paths (drive letter) and UNC paths (\\server\share) are used as-is.
    /// </summary>
    public string LogFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingNotes", "Data", "Logs");
}
