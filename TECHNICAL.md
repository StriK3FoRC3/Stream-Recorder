# Technical notes

For people who want to build or change the app. To just use it, see the [README](README.md).

## How recording works

- Streams are copied, not re-encoded. The file has the same quality as the stream.
- For a VRCDN RTSP link the app first uses the HTTP link of the same stream (`https://stream.vrcdn.live/live/NAME.live.ts`). If a recording does not start on one link, it tries the other one at once.
- Short interruptions are bridged in the same file. A few seconds are missing there. A longer one ends the file, and the next file starts when the stream is back.
- Listening plays the sound from the recording file, so it is a few seconds behind and opens no second connection.
- Direct links are recorded with FFmpeg. Twitch, YouTube, Kick and similar pages go through Streamlink.

## Build from source

You need Windows (64-bit) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

FFmpeg and Streamlink are not in this repository. Take the `tools` folder from the [release ZIP](https://github.com/StriK3FoRC3/Stream-Recorder/releases) and put it next to `build.ps1`, so that these files exist:

```
tools\ffmpeg\ffmpeg.exe
tools\streamlink\bin\streamlink.exe
```

Then run:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

- The finished app is in `dist\StreamRecorder`.
- Every run counts the dev number up (`V0.1.0-dev V1`, `-dev V2`, ...). `build.ps1 -Final` builds without the dev label.
- Rebuilding never touches `data`, `logs` or `Recordings` in that folder.

`dotnet test` runs the tests. Some of them need the `tools` folder and are skipped without it.

`StreamRecorder.exe --screenshot <folder>` saves pictures of every page with made-up sample data.

## Project layout

| Folder | What is in it |
| --- | --- |
| `src/StreamRecorder.App` | Window, pages, dialogs, tray icon, themes |
| `src/StreamRecorder.Engine` | Live checks, recording, repair, silence cutting |
| `src/StreamRecorder.Core` | Shared models and settings |
| `tests/StreamRecorder.Tests` | Tests |
