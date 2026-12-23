<div align="center">

<img src="assets/brand/pocketstacks-wordmark-dark.png" alt="Pocket Stacks" width="100%" />

<p>A fast, offline-first <b>Windows &amp; Linux</b> desktop companion for managing your <b>BOOX Picco</b> (3.97" 480×800 E-Ink reader) over USB Mass Storage — built with <b>Avalonia UI (.NET 8)</b> and <b>SkiaSharp</b>.</p>

<p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>

</div>

---

## Features

- **Dewey Decimal Stacks (`000–900`) & Custom Stacks**: Automatically organizes your library into populated Dewey Decimal classes (powered by Open Library DDC + subject fallback), with custom user stacks and instant in-app drag-and-drop re-shelving.
- **Selective Transfer Queue & Safe Sync**: Drag book covers onto the sidebar **Transfer Queue** (with a spring-loaded cover preview) to earmark exactly what goes onto your Picco, then sync with a simple checkbox prompt that pre-checks only 100% finished books and backs up progress + device-only books automatically.
- **Native `.opub` Conversion with Weighted Progress**: Compiles **EPUB**, **Markdown**, **Plain Text**, and **Rich Text** straight into native BOOX Picco `.opub` FlatBuffer books with character-weighted progress slots (so tiny front-matter pages don't skip you to 9%) and bidirectional progress carry-over.
- **Art Studio & Dual Sleep Screens**: Build monochrome E-Ink `480×720` book covers or `480×800` `.opg` sleep screens (Smart E-Ink Grayscale, Smooth Grayscale, Crisp Line Art, 1-Bit Atkinson Dither, double hairline frame, optional title/author banner) and assign **Menu Sleep** (replaces BOOX ads), **Book Sleep** (replaces cactuses), and **Power-Off** screens independently.
- **Offline-First Library & Live USB Detection**: Works fully offline with drag-and-drop file import, online cover search (**Open Library** / **Apple Books**), a persistent **Books Finished** log (`≥ 98%`), and safe 2-second USB polling.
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
app\PocketShelf.exe --convert-opub "path/to/book.epub" "path/to/book.opub" [--justify] [--strip-toc]
app\PocketShelf.exe --reindex-progress "path/to/book.opub"

# Build self-contained release packages for both platforms into dist/
python3 tools/build_release.py
```

---

## License

Licensed under **GNU GPL v3.0** — see [LICENSE](LICENSE).
