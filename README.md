# TiroliaDJ

Radio automation for DJs: two decks with crossfade, Auto DJ, microphone, music library and streaming to Icecast/Shoutcast.
C# / .NET 10 / Avalonia 12, for Windows 10/11 and Linux (64-bit).

Build: `dotnet build TiroliaDJ.sln`. Run: `dotnet run --project src/TiroliaDJ.App`.

## Download

Get the latest Windows zip or Linux tar.gz from the [Releases](../../releases) page. Unpack it and start `TiroliaDJ.App`.
Nothing needs to be installed on Windows. On Linux the stream needs `libmp3lame0`.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- Authors, reviewers and approvers: [dotPaddy](https://github.com/dotPaddy)
- Only releases built by the GitHub Actions workflow in this repository are signed.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.
It connects only to the stream server, and (if switched on in the settings) the station website, that the user fills in.

## Third-party components

Avalonia, NAudio, NVorbis, SkiaSharp, SQLite (MIT or public domain); NAudio.Lame / LAME, NLayer and TagLibSharp (LGPL), used as unmodified libraries.

## License

[MIT](LICENSE)
