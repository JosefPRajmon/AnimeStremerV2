# AnimeStremerV2

**Your own anime library in the browser.** A self-hosted web app built with ASP.NET Core that turns folders on a Synology NAS into a catalogue of series, plays them with styled subtitles and remembers where you stopped.

🇨🇿 [Česká verze](README.cs.md)

## How it works

1. **Mount your anime folder.** The container sees it read-only, your files are never changed.
2. **Click "Anime mám zde, importovat"** in the library page. Every subfolder becomes a series.
3. **Seasons and episodes are read from the names** (`1s`, `S2`, `Season 2`, `S02E05`), so `Overlord 1s` and `Overlord 2s` end up in one series.
4. **The rest happens in the background.** Covers, episode thumbnails and subtitles appear one after another, and new files are picked up every hour.
5. **Play.** The episode you open jumps to the front of the queue, so its subtitles are prepared first.

## Features

- Catalogue with categories, country of origin, age rating and search
- Import of an existing library without copying files, with visible progress
- Subtitles and fonts extracted from MKV files, external `.ass` and `.ssa` files attached automatically
- Subtitle menu with languages and track names; the last used language is turned on automatically
- Saved playback position for every user
- Series covers from the folder or from AniList, episode thumbnails taken from the video
- Conversion to MP4 for videos the browser cannot play; the original stays untouched
- Chunked upload of large videos
- Roles: administrator, content creator, subtitle creator, user

## Tech

| Area | Choice |
| --- | --- |
| Framework | ASP.NET Core MVC (.NET 10), C# |
| Data | Entity Framework Core with SQLite (Docker, NAS) or SQL Server (development) |
| Accounts | ASP.NET Core Identity with roles |
| Background work | `BackgroundService` with prioritized `Channel` queues |
| Video and subtitles | ffmpeg on the server, libass compiled to WebAssembly in the browser |
| Covers | AniList GraphQL API |
| Deployment | Docker image built, tested and published by GitHub Actions |

## Project structure

```
├── Controllers/          catalogue, episodes, library, users
├── Services/
│   ├── LibraryService.cs   folder scan, season and episode detection, import
│   ├── LibraryWatcher.cs   hourly scan and import progress
│   ├── MediaProcessor.cs   ffmpeg queues: subtitles, fonts, conversion
│   ├── ArtworkService.cs   covers and episode thumbnails
│   └── MediaStorage.cs     file paths and upload validation
├── ViewComponents/       reusable page parts
├── Views/                Razor pages and the video player
├── DbContextFile/        EF Core contexts (SQL Server, SQLite)
├── Migrations/           migrations for both databases
└── .github/              Docker build and end-to-end media test
```

## Install on a Synology NAS

Requires DSM 7.2 or newer with **Container Manager**.

1. Create a folder, e.g. `/volume1/docker/animeplayer`, with subfolders `data` and `media`.
2. Copy `docker-compose.yml` and `.env.example` into it, rename the latter to `.env` and fill in the administrator account and `LIBRARY_PATH`.
3. In Container Manager choose **Project → Create**, select the folder and use the existing `docker-compose.yml`.
4. Open `http://nas-address:8085` and sign in.

To update, stop the project and choose **Action → Build**. The newest image is downloaded; the database and media stay.

## Build and run

```
dotnet tool restore
dotnet ef database update --context AnimeDbContext
dotnet run
```

This uses SQL Server LocalDB. For SQLite set `Database__Provider=Sqlite` and `ConnectionStrings__DefaultConnection="Data Source=anime.db"`; the database is then created on first start.

## Tests

GitHub Actions builds the Docker image and runs [media-test.sh](.github/media-test.sh) against it: it generates an MKV file, imports it and checks subtitle and font extraction, the thumbnail and the conversion with real ffmpeg.

## Known limitations

- The user interface is partly Czech and partly English.
- Image-based subtitles (PGS, VobSub) are not supported.
- Extracting subtitles reads the whole video file, so the first preparation takes a while on a slow disk.
- Conversion runs on the CPU and can take longer than the episode itself on a NAS.
- Anyone who can reach the address can register. Keep the app in your home network or behind a VPN.

## License

No license has been chosen, all rights reserved. Please ask before using or sharing any part of the project.
