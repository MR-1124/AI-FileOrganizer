# Contributing to AI File Organizer

Thank you for your interest in contributing to AI File Organizer.

## License Scope

- AI File Organizer's own source code and documentation are licensed under the **Apache License, Version 2.0** ([LICENSE](LICENSE); decision summary in [LICENSE_DECISION.md](LICENSE_DECISION.md)).
- Contributions submitted for inclusion in this repository are governed by the terms of [LICENSE](LICENSE) (including the Apache-2.0 contributor patent grant).
- Third-party packages and Microsoft SDK components remain governed by their own licenses in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Separately licensed AI model weights, external AI provider APIs, and user files remain under their own respective terms.

## Prerequisites

- **OS:** Windows 11 (`x64`)
- **SDK:** `.NET 10` SDK (`10.0.x` targeting `net10.0` and `net10.0-windows10.0.26100.0`)
- **Windows Tooling:** Windows 11 SDK (`10.0.26100.0`) and Windows App SDK `2.7.0` (`Microsoft.Windows.SDK.BuildTools`)

## Local Build and Test Commands

```powershell
# Restore NuGet dependencies
dotnet restore AIFileOrganizer.slnx -p:Platform=x64

# Build full solution in Release (x64, warnings treated as errors)
dotnet build AIFileOrganizer.slnx -c Release -p:Platform=x64 --no-restore

# Run all automated unit, scanning, AI, and execution tests
dotnet test AIFileOrganizer.slnx -c Release -p:Platform=x64 --no-build --verbosity normal
```

Tests run strictly against disposable temporary directories and mocked HTTP adapters — local Ollama or live cloud API keys are not required.

## Pull Request and Safety Expectations

- Keep pull requests focused, small, and accompanied by unit/integration tests and matching doc updates.
- Ensure Windows CI (`.github/workflows/ci.yml`) passes cleanly before requesting review.
- Preserve non-negotiable safety invariants in [PRIVACY_AND_THREAT_MODEL.md](docs/security/PRIVACY_AND_THREAT_MODEL.md):
  - Never add silent file deletion or silent overwrite behavior.
  - Keep scanning, extraction, and AI inference read-only on user files (`AIFileOrganizer.Execution` is the sole module permitted to apply approved moves/renames).
  - Never persist raw extracted document text or image bytes in SQLite, settings, or logs.

## Do Not Commit Sensitive or Generated Files

Never commit or upload in PRs:
- Personal user folders, test exports from real drives, SQLite databases (`*.db*`), or DPAPI vaults (`*.dpapi`).
- API keys, `.env*` files, private code-signing certificates/keys (`*.pfx`, `*.pem`, `*.key`, `*.p12`, `*.snk`).
- Build/release outputs (`bin/`, `obj/`, `artifacts/`, `TestResults/`, `*.pdb`) or LLM model weights (`*.gguf`, `*.onnx`, `*.safetensors`).
