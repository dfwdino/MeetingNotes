<h1 align="center">Meeting Notes</h1>

<p align="center">Record, transcribe and summarize meetings on your own PC.</p>

<p align="center"><a href="https://www.buymeacoffee.com/nccapps"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-blue.png" alt="Buy Me a Coffee" height="50"></a></p>

## Updates

2026-12-31

- Search inside a meeting's summary and transcript (Ctrl+F)
- New screenshots on this page
- Descriptions of Ask questions, Encrypt and Settings on this page

---

### Main screen

![AI summary of a meeting](docs/screenshots/summary.png)

### Record

![Choosing the audio devices before recording](docs/screenshots/record.png)

### Search the transcript

![Searching inside a transcript](docs/screenshots/search.png)

### Ask questions

Ask about a meeting in your own words, such as "What did we decide about the budget?"
The AI on your PC answers from that meeting's transcript, and you can ask follow-up questions.

![Asking the AI about a meeting](docs/screenshots/ask.png)

### Encrypt

Lock a meeting with a password. Its transcript, summary, notes and questions are encrypted, and its audio recording is deleted.
Keep the password safe: it is never stored, so a forgotten one can't be recovered.

![An encrypted meeting waiting for its password](docs/screenshots/encrypted.png)

### Dark theme

![The app in its dark theme](docs/screenshots/dark.png)

### Settings

- **Transcription:** the Whisper model, its accuracy, and names or terms it should recognize
- **AI:** Ollama or LM Studio, which model to use, and the summary prompt
- **Recording:** MP3 or WAV, auto-stop after silence, and whether new meetings are summarized or encrypted by default
- **Audio devices:** which system audio and microphone to record
- **App watcher:** offers to record when an app such as Zoom or Teams is in use
- **General:** light, dark or system theme, where recordings are stored, and exporting all meetings

![The settings page](docs/screenshots/settings.png)

---

Summaries and questions need [Ollama](https://ollama.com) or [LM Studio](https://lmstudio.ai).
