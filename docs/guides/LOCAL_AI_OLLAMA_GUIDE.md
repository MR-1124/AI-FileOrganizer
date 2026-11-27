# Local AI Setup & Optional Ollama Smoke Test Guide (Phase 4)

**Status:** Optional User-Managed Feature (App builds, launches, scans, and passes all automated tests without Ollama or any model installed.)

---

## 1. Design & Privacy Guarantees

- **Loopback Only:** `OllamaLocalProvider` accepts only loopback addresses (`localhost`, `127.0.0.1`, `::1`). Remote hosts and HTTP redirects are blocked.
- **No Bundled or Auto-Pulled Models:** AI File Organizer never downloads models automatically and never bundles weights.
- **User Opt-In Controls:**
  - Deep scanning does **not** send file excerpts to AI unless **Enable Local AI File Analysis** is enabled in **Settings**.
  - Vision image analysis requires a **separate opt-in** and is enabled only if the selected local model advertises `vision` capability via `POST /api/show`.
- **Phase 4 Scope Boundary:** Local AI outputs semantic descriptions, category labels, up to 5 topic tags, and confidence/abstention signals only. It **never** proposes destination paths, renames, moves, or deletions (those begin in Phase 6).
- **Ephemeral Content Handling:** Extracted text and image bytes stay in memory only for the duration of one item's analysis and are cleared/zeroed immediately in `finally` / `Dispose()`. They are never written to SQLite or log files.

---

## 2. User-Managed Setup (Optional)

1. Install [Ollama](https://ollama.com/) on Windows and verify it listens on `http://localhost:11434`.
2. Pull a model of your choice. Example multimodal reference model:
   ```powershell
   ollama pull gemma4:e4b
   ```
   > **Hardware Note:** Model disk size, RAM/VRAM usage, and inference latency depend heavily on your chosen model quantization and CPU/GPU/NPU hardware. `gemma4:e4b` is an example reference—not guaranteed lightweight on low-RAM machines. Choose a smaller text-only model if your machine has limited memory, or leave Local AI disabled to use metadata & local parsers only.
3. Open **AI File Organizer** → **Settings & Baseline** → **Check Ollama Status**:
   - Confirm `Connected (Loopback)` and select an installed model from the dropdown.
   - Verify the **Text Capability** and **Vision Capability** indicators match your model.
   - Enable **Enable Local AI File Analysis** (and optionally **Opt-in Vision Analysis** if supported).

---

## 3. Optional Manual Smoke Test (Not Required for CI)

Use an **isolated temporary test folder** with small non-sensitive files—never point smoke tests at personal/sensitive folders:

1. Start Ollama locally (`ollama serve` if not already running as a service) with an installed model (e.g. `gemma4:e4b`).
2. Verify Ollama REST endpoints respond on loopback:
   ```powershell
   Invoke-RestMethod http://localhost:11434/api/tags
   ```
3. Launch AI File Organizer (`dotnet run --project src/AIFileOrganizer.App/AIFileOrganizer.App.csproj -p:Platform=x64`).
4. Go to **Settings & Baseline**:
   - Click **Check Ollama Status** → confirm installed models populate and capabilities (`Supported` / `Not Supported`) update.
   - Test entering `https://example.com` in the URL field and clicking **Check Ollama Status** → confirm `Loopback Policy` error blocks it immediately.
   - Restore `http://localhost:11434`.

---

## 4. Troubleshooting

- **"Ollama is not running or unreachable on localhost":** Start the Ollama desktop app or run `ollama serve`, then click **Check Ollama Status**.
- **"No local models are installed":** Run `ollama list` in PowerShell to inspect installed tags; pull one manually if desired.
- **Vision toggle disabled:** Either **Enable Local AI File Analysis** is off, or the selected model's `/api/show` `capabilities` list did not include `"vision"`.
- **Timeout or slow responses:** Large models running on CPU-only systems can exceed the default `45s` per-item timeout; switch to a smaller model or disable Local AI during bulk scans.
