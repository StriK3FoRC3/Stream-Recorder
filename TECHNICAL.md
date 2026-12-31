# Technical notes

For people who want to build or change the app. To just use it, see the [README](README.md).

## How recording works

- Streams are copied, not re-encoded. The file has the same quality as the stream.
- For a VRCDN RTSP link the app first uses the HTTP link of the same stream (`https://stream.vrcdn.live/live/NAME.live.ts`). If a recording does not start on one link, it tries the other one at once.
- Short interruptions are bridged in the same file. A few seconds are missing there. A longer one ends the file, and the next file starts when the stream is back.
- Listening plays the sound from the recording file, so it is a few seconds behind and opens no second connection.
- Direct links are recorded with FFmpeg. Twitch, YouTube, Kick and similar pages go through Streamlink.
- Every stream is checked once per check time (120 seconds by default, for direct links and for pages). VRCDN streams are checked at fixed times that are spread evenly, because VRCDN refuses all checks when too many names are asked in a short time. A refused check says nothing about the stream, so it changes nothing.
- Converting a finished recording to another file type needs free disk space for a second copy. Without it the recording stays as it was recorded.
- The files in `data` are never written over when the app could not read them at start because another program was using them. The app says so on the Activity page and saves again after a restart.

## How the repeat check works

- FFmpeg makes a fingerprint of the sound of each finished recording (chromaprint). It is kept in `data\repeat-cache`. One hour of sound takes a few seconds.
- Recordings are compared only with other recordings of the same DJ. A DJ is known by the name of the stream: the current name of the stream the recording came from, or the name noted in the recording when that stream is gone. Results and keep marks are in `data\repeats.json`.
- The percent of a recording is the share of it, waiting loops left out, that is also in earlier recordings of the same DJ that still exist. Sound that plays again inside the same recording does not count.
- A recording that is being recorded, converted, repaired or cut is never read. A running read is stopped before the app renames, replaces or deletes that file.
- Removing always means the Recycle Bin. The automatic rule only acts on a recording that just ended. A recording is only removed when the sound that makes it a repeat is in recordings that stay.
- No repeat is removed while `repeats.json` or `history.json` could not be read at start, because the keep marks are not known then.
- The check runs in the background at low priority.
- A fingerprint that is clearly shorter than the recording (read error, broken time stamps) is not trusted: the recording is shown with a problem, is compared with nothing and is never removed.
- The check also counts all the sound in the file, every audio track, without looking at its time stamps. When that is clearly more than the fingerprint holds, the same happens.
- A stream added without a name can get one that names nobody (`watch`, the server). Its recordings are compared only with each other.
- The comparison runs on a few own threads at low priority (a quarter of the CPU cores). After every finished recording the whole DJ is compared again; that takes about 1 second with 16 recordings and about 3 seconds of full load with 50.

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
- Every run counts the dev number up (`V0.2.0-dev V1`, `-dev V2`, ...). `build.ps1 -Final` builds without the dev label.
- Rebuilding never touches `data`, `logs` or `Recordings` in that folder.

`dotnet test` runs the tests. Some of them need the `tools` folder and are skipped without it.

`StreamRecorder.exe --screenshot <folder>` saves pictures of every page with made-up sample data.

`dotnet run --project src/StreamRecorder.Repeats.Cli -- scan "<recordings folder>"` checks a folder without the app and writes a report to `obj\repeats\out`. `eval` measures how well repeats are found. Notes on the method are in `docs\repeats`.

Two tests check the engine against a real folder of recordings. They only run when `SR_REPEATS_LIBRARY` (recordings folder) and `SR_REPEATS_CACHE` (fingerprint folder) are set. They never change that folder.

## Project layout

| Folder | What is in it |
| --- | --- |
| `src/StreamRecorder.App` | Window, pages, dialogs, tray icon, themes |
| `src/StreamRecorder.Engine` | Live checks, recording, repair, silence cutting |
| `src/StreamRecorder.Core` | Shared models and settings |
| `tests/StreamRecorder.Tests` | Tests |
| `src/StreamRecorder.Repeats` | Audio fingerprints and matching for the repeat check |
| `src/StreamRecorder.Repeats.Cli` | Command line tool `repeats` for tests and tuning |
| `tests/StreamRecorder.Repeats.Tests` | Tests of the repeat check |
