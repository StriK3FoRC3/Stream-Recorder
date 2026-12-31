# Stream Recorder
<div align="center">
    <img src="Screenshot1.png" width="700px">
</div>

⚠️Disclaimer⚠️: This app was created with the help of Claude. 
If you don't like vibe coded programs, don't use it. Please report any bugs you find, and feel free to suggest new features.
<br/>
<br/>
<br/>
Stream Recorder watches your favorite streams and records them by itself when they go live. It was made for VRChat DJs who stream on VRCDN, so you never miss a set. It also works with Twitch, YouTube and Kick.<br>
any issues? contact me on [Discord](https://discord.com/users/687223692664504350)<br>

> This is an early test version. Some things may not work right yet.

> Please ask the DJ or streamer before you share a recording. It is their work.

## What can it do?

- **Record by itself.** Add a stream once. When it goes live, the recording starts. When it ends, the file is saved.
- **Record several streams at the same time.**
- **Keep the full quality.** The video and sound are saved exactly as they were streamed.
- **Survive short dropouts.** If the connection is gone for a moment, the recording goes on in the same file.
- **Let you listen** to a stream while it is being recorded.
- **Cut out silence.** Long quiet parts can be removed when the recording is finished. This is off at first.
- **Remove very short recordings**, for example when someone only tested their stream. This is off at first.
- **Look the way you like.** You can change the colors and give every DJ a picture.
- **Find repeats.** Some DJs play the same set again. The Repeats tab shows how much of a recording was already played in an earlier recording of the same DJ.

## What do I need?

- A PC with Windows 10 or 11 (64-bit)
- Free disk space. One hour is often 1 to 3 GB. The app stops recording when less than 50 GB is free, you can lower that number in **Settings**.

Nothing else has to be installed.

## How do I install it?

1. Go to the [download page](https://github.com/StriK3FoRC3/Stream-Recorder/releases) and download the file `Stream-Recorder-v0.2.1-Portable-win-x64.zip`.
2. Right-click the file and choose **Extract All**. Pick a normal folder, for example in Documents.
3. Open the new folder and double-click **StreamRecorder**.

Windows may show a blue warning, because the app is new and not signed. If you trust it, click **More info**, then **Run anyway**.

## How do I use it?

1. Click **Add stream**.
2. Type a name and paste the link of the stream. Save.
3. Leave the app running. That's it.

Each stream has an **Auto** switch. While it is off, the stream is not checked. The record button and **Check now** still work.

Closing the window does not stop the app. It keeps working in the tray, next to the clock. To really close it, right-click the icon there and choose **Exit**.

**Which links work?**

| Site | Example |
| --- | --- |
| VRCDN | `https://stream.vrcdn.live/live/NAME.live.ts` or `rtspt://stream.vrcdn.live/live/NAME` |
| Twitch | `https://www.twitch.tv/NAME` |
| YouTube | `https://www.youtube.com/@NAME` |
| Kick | `https://kick.com/NAME` |

**Have a whole list?** Click **Import** and paste it: one stream per line, first the name, then the link.

<div align="center">
    <img src="Screenshot2.png" width="700px">
</div>

| Page | What you can do there |
| --- | --- |
| **Streams** | See who is live, start or stop a recording, listen, turn automatic recording on or off |
| **Recordings** | Play your recordings, open their folder, repair or delete them |
| **Repeats** | See which recordings were played before, and move repeats to the Recycle Bin |
| **Activity** | See what the app did and when |
| **Settings** | Choose the folder and file type, start with Windows, notifications, silence, colors |

**Repeats.** Open the Repeats tab and press **Check all now**. The first check reads every recording once. That can take a few minutes. After that every recording shows a percent: how much of it was played before.

- **Check new recordings** checks every new recording by itself when it is finished.
- **Move repeats to the Recycle Bin** moves a new recording to the Recycle Bin when at least the chosen percent was played before. It is off at first. Only the new recording is moved. The earlier one stays. Nothing is deleted for good.
- **Keep this recording** (in the menu of a row) protects a recording from that.
- **Clean up now** looks at all checked recordings and asks before it moves anything.
- Recordings are only compared with other recordings of the same DJ. A DJ is known by the name of the stream.
- A recording that could only be read in part is shown with a problem. It is never moved.

## Where are my recordings?

In the `Recordings` folder next to the app, with one folder per DJ. You can pick another place in **Settings**.

The files are MKV. If your player does not open them, use [VLC](https://www.videolan.org/vlc/) or switch to **MP4** in **Settings**.

## Something is not working?

- **A stream is live, but the app does not notice.** Go to **Settings** and change **Live check** from **Fast** to **FFmpeg**.
- **Recording does not start.** Check that **Auto-record** is on, at the top and next to the stream. Also check your disk space: with less than 50 GB free the app does not record. You can lower that under **Settings > Stop when disk space is below**.
- **Kick does not work.** It needs Chrome, Edge or another Chromium browser on your PC.
- **YouTube does not work.** YouTube sometimes wants to check that you are not a bot. Try again later.
- **Twitch or YouTube suddenly stopped working.** They change things often. Look for a new version of this app.
- **It is something else.** Contact me on [Discord](https://discord.com/users/687223692664504350) or [report it here](https://github.com/StriK3FoRC3/Stream-Recorder/issues).

Good to know: while recording, the app counts as one viewer of the stream.

## Is my data private?

Yes. Your stream list, settings and recordings stay in the app folder on your PC. The app only connects to the streams you add.

If you send someone the log files for help: they contain the names and links of your streams.

The repeat check runs only on your PC. No sound leaves it.

## How do I update it?

Close the app, then copy the new files over the old ones. Your streams, settings and recordings stay.

## How do I remove it?

Turn off **Start with Windows** in **Settings**, close the app and delete its folder. Your recordings are in there too, so move them first if you want to keep them.

## More

- For developers: [technical notes](TECHNICAL.md)
- License: free for noncommercial use, see [LICENSE.txt](LICENSE.txt)
- Programs from other people that are included: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
