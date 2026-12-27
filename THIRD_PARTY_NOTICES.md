# Third-party software

The download contains these programs and libraries. They belong to their authors and keep their own licenses. They are not covered by the license of Stream Recorder.

| Software | Used for | License | Source code |
| --- | --- | --- | --- |
| [FFmpeg](https://ffmpeg.org) 9.1, full build by [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) (`tools\ffmpeg`) | Recording and converting | GPL v3, see `tools\ffmpeg\LICENSE.txt` | [FFmpeg](https://ffmpeg.org/download.html), [build](https://github.com/GyanD/codexffmpeg) |
| [Streamlink](https://streamlink.github.io) 8.6.3, portable Windows build (`tools\streamlink`) | Opening Twitch, YouTube and Kick | BSD 2-Clause, see `tools\streamlink\LICENSE.txt` | [Streamlink](https://github.com/streamlink/streamlink), [build](https://github.com/streamlink/windows-builds) |
| FFmpeg n9.0.1, part of the Streamlink build (`tools\streamlink\ffmpeg`) | Used by Streamlink | GPL v3, see `tools\streamlink\ffmpeg\LICENSE.txt` | [build and source](https://github.com/streamlink/FFmpeg-Builds), exact commit in `BUILDINFO.txt` |
| Python and Python packages, part of the Streamlink build | Used by Streamlink | See `tools\streamlink\Python\LICENSE.txt` and the `licenses` folders in `tools\streamlink\pkgs` | [Python](https://www.python.org), [PyPI](https://pypi.org) |
| [.NET 10](https://github.com/dotnet/runtime) and [WPF](https://github.com/dotnet/wpf) | Runs the app | MIT | Same links |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | App code | MIT | Same link |
| [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) | Tray icon | MIT | Same link |

FFmpeg and Streamlink are separate programs. Stream Recorder only starts them, and they were not changed.
