![Pocket Shelf](assets/brand/pocketshelf-wordmark-dark.png)

# Pocket Shelf

A cross-platform **Windows & Linux** desktop app built with **Avalonia UI (.NET 8)** and **SkiaSharp** for managing the **BOOX Picco** (3.97" 480×800 E-Ink reader) over USB Mass Storage (`BOOX TILE`).

## Install

### Linux (One-Line Install — No .NET Required)
```bash
curl -fsSL https://github.com/sheeshfr/Pocket-Shelf/releases/latest/download/install-linux.sh | bash
```
Or download `PocketShelf-v1.0.0-linux-x64.tar.gz` from [Releases](https://github.com/sheeshfr/Pocket-Shelf/releases/latest), extract anywhere, and double-click **`Install Pocket Shelf.desktop`** (or run `./install.sh`). Installs to `~/.local/share/PocketShelf` and preserves your `library/` across updates.

### Windows
Download `PocketShelf-v1.0.0-win-x64.zip` from [Releases](https://github.com/sheeshfr/Pocket-Shelf/releases/latest), extract anywhere, and run **`PocketShelf.exe`** (self-contained, no .NET install required).

## Features
- **Cyber Default Theme + 14 Palettes**: Ships with the **Cyber** (Violet & Neon Aqua) theme as default, plus 13 additional light and dark 60/30/10 palettes in Settings.
- **Drag & Drop Book Import**: Drag `.epub`, `.md`/`.markdown`, `.txt`, `.rtf`, or `.opub` files directly onto the Library view to import and convert automatically using your default import settings.
- **Built-In Auto-Updater**: Checks GitHub Releases (`sheeshfr/Pocket-Shelf`) for new versions on launch (toggleable in **Settings → Updates**), supports manual **Check for Updates**, and downloads/installs updates with SHA-256 verification and automatic restart.
- **Auto-Detection, Disconnect Safety & Offline-First Library**: Continuously polls USB mount status every 2 seconds on Windows and Linux without freezing on unresponsive ports, cleanly switches to offline mode on unplug, and displays `2:3` (`480×720`) book covers matching official Picco `.opub` specs.
- **Book Detail Hero & Art Studio**: Create custom `480×720` (`2:3`) monochrome E-Ink covers or `480×800` (`3:5`, `502,864`-byte `BLAG`) `.opg` sleep screens (Smart E-Ink Auto Grayscale, Smooth Grayscale, Crisp Line Art, 1-Bit Atkinson Dither, double hairline frame, optional title/author banner), or search covers from **Open Library** / **Apple Books**.
- **Native Document → OPUB (`BFPE`) Conversion**: Compiles **EPUB**, **Markdown**, **Plain Text**, and **Rich Text** into native BOOX Picco `.opub` FlatBuffer books with bidirectional reading progress/stats carry-over, `.opub` → `.epub` export, and CLI `--convert-opub`.
- **In-Place EPUB Optimizer**: Shrinks embedded images to max `460px` grayscale, enforces left-aligned CSS 2.1, and optionally strips in-book TOC pages.
- **Bundled E-Ink Fonts, Screenshots, Stats & Device Settings**: Includes 7 free static TrueType fonts (**OpenDyslexic 3**, **Atkinson Hyperlegible**, **Literata**, **Charis SIL**, **EB Garamond**, **IBM Plex Serif**, and **Lexend**), system font import, capture archiving, 24-hour reading activity, and `.onyx/settings.json` + `reader_config.json` editing (with automatic `.bak` backups).

## Build from Source
```bash
# Linux (framework-dependent local build)
dotnet publish src/PocketShelf.csproj -c Release -r linux-x64 --self-contained false -o app-linux
./launch_linux.sh --self-test
./launch_linux.sh --convert-opub "path/to/book.epub" "path/to/book.opub" [--justify] [--strip-toc]

# Windows (framework-dependent local build)
dotnet publish src/PocketShelf.csproj -c Release -r win-x64 --self-contained false -o app
app\PocketShelf.exe --convert-opub "path\to\book.epub" "path\to\book.opub" [--justify] [--strip-toc]

# Build self-contained release packages for both platforms into dist/
python3 tools/build_release.py
```

## Brand Assets
Master SVG, multi-size Windows `.ico`, transparent PNGs, light/monochrome variants, wordmarks, and a `480×800` BOOX Picco sleep screen live in `assets/brand/`.

## License
GNU GPL v3.0 — see [LICENSE](LICENSE).
