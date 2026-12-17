# JellyFixer (Jellyfin plugin)

Adds a **Report a problem** button to movies and episodes. Someone says the video, audio or subtitles are
bad, and an AI agent (Claude) finds a replacement through Sonarr, Radarr and Bazarr.

- The button shows in Jellyfin's own web interface: browser, desktop app and the standard phone apps. Android TV,
  Streamyfin and Moonfin can't show it.
- Open Seerr issues count as reports too, if you enter Seerr's address and key. A fixed one gets a comment and is
  resolved; one that can't be fixed gets a comment and stays open. Closing an issue cancels its repair unless a
  download has started, and reopening one starts a new try. "Other" issues and whole seasons are left to you.
- The button can be turned off in the settings, for example when everyone reports through Seerr.
- Claude only chooses. Plain code checks the choice and carries it out. It can't touch any other title, and it has
  no delete tool.
- A new file is checked (readable, right length, plays, right languages) before a report counts as fixed.
- After 3 failed attempts you get an entry in Jellyfin's activity log, and a webhook message if you set one.

## Setup

1. Needs Jellyfin 12.2+ and the *File Transformation* plugin.
2. In Sonarr and Radarr, set a recycle bin (Settings → Media Management, *Show Advanced*). Importing a replacement
   deletes the old file, so without a bin every report stays in dry run.
3. Dashboard → Plugins → JellyFixer: enter the keys, addresses and subtitle languages, save, then **Test saved connections**.
4. Leave **Dry run** on until you have seen a few choices you agree with. Reports made meanwhile are repaired
   when you turn it off.

## Limits

3 attempts per report, 10 reports started per day, 12 hours per download. Season packs are never used, because
they would replace episodes nobody reported. Subtitle timing can't be verified, so those end as "New subtitles added".

Sent to Anthropic: title, file details, release names and the viewer's note. Not sent: user names, folders, keys.

## Build

Only Docker is needed; everything runs in `mcr.microsoft.com/dotnet/sdk:10.0`.

```sh
./build.sh test
./build.sh package   # dist/JellyFixer_1.1.0.0/ and a zip
```

`tests/e2e/standins.py` imitates Sonarr, Radarr, Bazarr, Seerr and the Claude API, for a full run in a throwaway Jellyfin.
Set `ANTHROPIC_BASE_URL` in that container to point at it.
