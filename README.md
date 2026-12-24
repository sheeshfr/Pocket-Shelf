<div align="center">

<img src="assets/brand/pocketstacks-wordmark-dark.png" alt="Pocket Stacks" width="100%" />

<p>A fast, offline-first <b>Windows &amp; Linux</b> desktop companion for managing your <b>BOOX Picco</b> (3.97" 480×800 E-Ink reader) over USB Mass Storage — built with <b>Avalonia UI (.NET 8)</b> and <b>SkiaSharp</b>.</p>

<p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>

</div>

---

## Features

- **Stacks Home, Fiction/Nonfiction & Dewey Decimal Stacks (`000–900`)**: 15-latest **Stacks** home grid, dedicated **Fiction** and **Nonfiction** sidebar subtabs (with Nonfiction organized into `000–900` Dewey Decimal stacks and `800 Literature` separated from Fiction), online DDC + subject auto-classification, custom stacks, and in-app drag-and-drop re-shelving.
- **Viewport Virtualization & Lazy Cover Decoding**: Custom `VirtualizedCardGrid` renders only on-screen cards plus an overscan buffer and decodes cover/image bitmaps on demand so large libraries stay instant.
- **Selective Transfer Queue & Safe Sync**: Drag covers onto the sidebar **Transfer Queue** (with spring-loaded cover preview), auto-sync modified books and images, use a collapsible **Remove books** dropdown that pre-checks only 100% finished books, and run automatic device **Auto-Hygiene** (`summary.json` cleanup + `library.dirty` refresh).
- **Visual Reader Studio & Offline Settings Queueing**: Live `480×800` E-Ink bezel preview with real `.ttf` font rendering, 5 one-click reading profiles, and offline settings queueing that applies automatically on next sync.
- **Reading State & Streak Vault + Books Finished View**: Auto-backs up reading stats, daily streaks, and per-book progress to `library/vault/`, adds one-click Finish/Reset on Book Detail, and tracks completed books (`≥ 98%`) in a dedicated **Books Finished** view.
- **Native `.opub` Conversion & Batch Import CLI**: Compiles **EPUB**, **Markdown**, **Plain Text**, and **RTF** into native BOOX Picco `.opub` FlatBuffer books with character-weighted progress slots, bidirectional progress carry-over, and `--import-dir` batch import with online metadata/cover lookup.
- **Dedicated Images Tab & Art Studio**: Top-level **Images** library and monochrome E-Ink studio for `480×720` covers and `480×800` `.opg` sleep images (Smart E-Ink Grayscale, Smooth Grayscale, Crisp Line Art, 1-Bit Atkinson Dither, non-destructive master originals, and byte-exact `.opg` sync diffing).
- **Bundled E-Ink Fonts & Auto-Sync**: Ships with 7 free static TrueType fonts (**OpenDyslexic 3**, **Atkinson Hyperlegible**, **Literata**, **Charis SIL**, **EB Garamond**, **IBM Plex Serif**, and **Lexend**) plus custom/system font import — automatically rolled out during Device Sync.
- **14 Curated Palettes & Auto-Updater**: Includes Cedar's 14 light/dark 60/30/10 themes in **Settings → Appearance & Theme** and one-click SHA-256 verified updates from GitHub Releases (`sheeshfr/Pocket-Stacks`).

---

## Screenshots

<p align="center">
  <img src="assets/preview_library.png" width="48%" alt="Pocket Stacks Library" />
  &nbsp;
  <img src="assets/preview_detail.png" width="48%" alt="Pocket Stacks Book Detail" />
</p>

---

## Downloads & Installation

### Windows
Download the latest `PocketShelf-v*-win-x64.zip` from [Releases](https://github.com/sheeshfr/Pocket-Stacks/releases/latest), extract anywhere, and run **`PocketShelf.exe`** (self-contained, no .NET install required).

### Linux
One-line install (no .NET required):
```bash
curl -fsSL https://github.com/sheeshfr/Pocket-Stacks/releases/latest/download/install-linux.sh | bash
```
Or download the latest `PocketShelf-v*-linux-x64.tar.gz` from [Releases](https://github.com/sheeshfr/Pocket-Stacks/releases/latest), extract anywhere, and double-click **`Install Pocket Shelf.desktop`** (or run `./install.sh`). Installs to `~/.local/share/PocketShelf` and preserves your `library/` across updates.

---

## Building from Source

```bash
# Windows (framework-dependent local build)
dotnet publish src/PocketShelf.csproj -c Release -r win-x64 --self-contained false -o app
app\PocketShelf.exe --self-test

# Linux (framework-dependent local build)
dotnet publish src/PocketShelf.csproj -c Release -r linux-x64 --self-contained false -o app-linux
./launch_linux.sh --self-test

# CLI helpers
app\PocketShelf.exe --import-dir "path/to/epubs"
app\PocketShelf.exe --convert-opub "path/to/book.epub" "path/to/book.opub" [--justify] [--strip-toc]
app\PocketShelf.exe --reindex-progress "path/to/book.opub"

# Build self-contained release packages for both platforms into dist/
python3 tools/build_release.py
```

---

## License

Licensed under **GNU GPL v3.0** — see [LICENSE](LICENSE).
