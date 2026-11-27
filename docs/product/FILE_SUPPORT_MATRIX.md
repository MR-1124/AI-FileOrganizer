# File Support Matrix (v1 Baseline)

**Policy:** AI File Organizer makes **no claim** of supporting "all file types." Support is explicit, bounded, and verified by content sniffing (magic bytes / structural headers) rather than trusting file extensions alone. Every parser runs inside strict byte, page, archive-entry, and timeout bounds.

---

## 1. Initial File-Type Coverage Matrix

| File Family | Extensions (Hint Only) | Content Detection Check | Surface Scan Extraction | Deep Scan Extraction | AI Text / Vision Available | Hard Limits (v1 Defaults) | Failure / Unsupported Handling |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Plain & Structured Text** | `.txt`, `.md`, `.csv`, `.json`, `.xml`, `.html`, `.htm`, `.log` | UTF-8 / UTF-16 BOM & valid text heuristic (reject if binary NUL bytes exceed threshold) | Path, name, ext, size, timestamps | Bounded text read + line count + encoding; HTML strips scripts/tags | **Text AI** (bounded sanitized snippet) | Max read: `64 KB` or `8,000 chars`; Parse timeout: `2s` | Binary disguised as `.txt` flagged `Binary/Misnamed`; falls back to metadata only |
| **PDF Documents** | `.pdf` | `%PDF-` header magic bytes | Path, name, ext, size, timestamps | Bounded text from first N pages + PDF metadata (`Title`, `Author`, `Subject`, `CreationDate`) | **Text AI** (extracted text + metadata) | Max file size: `50 MB`; Max pages read: `10`; Max text: `8,000 chars`; Timeout: `5s` | **Scanned/Image-only PDF** (0 extractable text) or **Password-Protected/Encrypted PDF** explicitly flagged (`Scanned PDF — no text layer` / `Encrypted PDF`); falls back to metadata only |
| **Office Open XML** | `.docx`, `.xlsx`, `.pptx` | ZIP magic bytes (`PK\x03\x04`) + `[Content_Types].xml` & expected OOXML part | Path, name, ext, size, timestamps | Bounded paragraph/sheet/slide text + core properties (`dc:title`, `dc:creator`, `dcterms:created`) | **Text AI** (bounded text + doc metadata) | Max file size: `50 MB`; Max extracted text: `8,000 chars`; Max sheets/slides: `15`; ZIP entry safety limits; Timeout: `5s` | Legacy binary `.doc`/`.xls`/`.ppt` or encrypted OOXML reported as `Unsupported Legacy / Encrypted Office`; metadata-only fallback |
| **Raster Images** | `.jpg`, `.jpeg`, `.png`, `.webp` | Magic bytes (`FF D8 FF`, `89 50 4E 47`, `RIFF....WEBP`) | Path, name, ext, size, timestamps | Dimensions, format, safe EXIF subset (`DateTaken`, `CameraModel`; GPS stripped by default before AI) | **Opt-In Vision AI** (original file bytes if `<= 2 MB`) + Metadata | Max metadata parse file: `50 MB`; Vision pixel upload cap: `<= 2 MB` (files `> 2 MB` use metadata only; in-app image resizing not implemented in v1); Timeout: `5s` | Corrupt image header flagged `Corrupt Image`; Vision AI disabled unless user explicitly opts in |
| **Audio & Video** | `.mp3`, `.wav`, `.flac`, `.m4a`, `.mp4`, `.mkv`, `.mov`, `.avi` | Container signatures (`ID3`/MP3 sync, `RIFF WAVE`, `RIFF AVI `, `fLaC`, ISO BMFF `ftyp`, EBML `1A 45 DF A3`) | Path, name, ext, size, timestamps | Bounded `2 MB` header-slice metadata: WAV (`sampleRateHz`, `channels`, `durationMs`), AVI (`width`, `height`, `durationMs`), FLAC (`STREAMINFO`, `VORBIS_COMMENT`), MP3 (`ID3v2` `TIT2`/`TPE1`/`TALB`), MP4/M4A/MOV (`moov`/`mvhd` duration if within `2 MB` slice), MKV (EBML container tag) | **Metadata-only AI** (No audio transcription or frame analysis in v1) | Header/tag read max `2 MB` slice (`2s` timeout); does **not** seek past `2 MB` to EOF for trailing `ID3v1` or end-of-file `moov` atoms | Reported as `Media metadata only (transcription/frame analysis deferred)`; large MP4/MOV with trailing `moov` beyond `2 MB` marked `Partial`; corrupt headers marked `Corrupt` |
| **ZIP Archives** | `.zip` | `PK\x03\x04` / `PK\x05\x06` header | Path, name, ext, size, timestamps | Bounded archive manifest: entry names, uncompressed sizes, folder depth, encrypted flag | **Manifest Metadata AI** (entry names only; **never extracts**) | Max file size: `500 MB` (central directory read); Max entries listed: `200`; Max path depth: `16`; Timeout: `3s` | Encrypted/corrupt central directory flagged `Encrypted/Corrupt Archive`; non-ZIP archives (`.7z`, `.rar`, `.tar.gz`) marked `Unsupported Archive Format (Metadata Only)` in v1 |
| **Executables, Databases, Unknown, Corrupt, Encrypted** | `.exe`, `.dll`, `.msi`, `.iso`, `.db`, `.sqlite`, `.bin`, unknown, encrypted | Non-text binary signature or failed parser validation | Path, name, ext, size, timestamps | **None** (never executed, mounted, or brute-forced) | **Metadata-only AI** (or explicit abstention) | `0 bytes` content read beyond magic-byte sniff (`<= 4 KB`) | Explicitly surfaced in Scan Errors/Skipped & Proposal Inspector with reason (`Unsupported Binary`, `Encrypted`, `Corrupt`, `Extension Mismatch`) |

---

## 2. Content Sniffing & Safety Rules

1. **Extension-Agnostic Sniffing:** Deep parsers inspect the leading `<= 4 KB` header bytes before dispatching a specialized parser. If a `.pdf` file does not begin with `%PDF-`, it is flagged as `Extension/Content Mismatch` and not fed to the PDF parser.
2. **Never Execute or Auto-Extract:** `.exe`, `.bat`, `.ps1`, `.msi`, `.vbs`, and archives are never executed, evaluated, or extracted to disk.
3. **ZIP Bomb & Recursion Defense:** OOXML and ZIP manifest readers inspect the central directory only (no decompression for `.zip` manifests; bounded uncompressed stream limits for OOXML XML parts, e.g., max `5 MB` per XML part, max compression ratio guard `100:1`).
4. **GPS / Sensitive EXIF Stripping:** Image metadata extraction omits GPS latitude/longitude coordinates from AI prompts by default unless a user explicitly enables location-based photo sorting in future settings.
5. **Untrusted Text Sanitization:** Control characters are stripped, extracted snippets are truncated at hard character limits, and snippets are wrapped as untrusted data blocks (never concatenated as raw instructions).

---

## 3. Parser Extensibility Contract

Future file formats (e.g., `.eml`, `.msg`, `.rtf`, `.heic`, `.7z`, `.tar`) are added by implementing a single interface and registering it in the DI container—without modifying UI or file-operation code:

- `IFileContentParser`
  - `string ParserId`
  - `FileFamily Family`
  - `IReadOnlySet<string> HintExtensions`
  - `bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)`
  - `Task<ExtractionResult> ExtractAsync(FileEntry entry, ExtractionLimits limits, CancellationToken ct)`
- `ParserRegistry` selects the highest-priority parser whose `CanParse` signature matches, enforces an outer `CancellationTokenSource` timeout wrapper, and maps any parser exception to a typed `ExtractionStatus` (`Success`, `Partial`, `Encrypted`, `Corrupt`, `Unsupported`, `Timeout`, `AccessDenied`).
