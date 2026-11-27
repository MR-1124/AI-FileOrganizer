# Software License Decision Record — Apache-2.0 Selected

**Status:** **Adopted — Apache License, Version 2.0 (`Apache-2.0`).**
**Applies To:** AI File Organizer's own source code and documentation in this repository (see the canonical [LICENSE](LICENSE) at repository root).

## Decision Rationale

Maintainer selected **Apache-2.0** for the project's own code and documentation:
- Permits commercial use, modification, and redistribution with minimal friction.
- Provides an **explicit contributor patent grant** and automatic patent termination/retaliation clause (unlike MIT, which does not include an explicit patent grant).
- Cleanly compatible with the repository's existing `MIT`, `Apache-2.0`, and Microsoft SDK dependencies listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) (where LGPL media libraries were intentionally avoided).

## Scope Boundaries

The root [LICENSE](LICENSE) applies **only** to AI File Organizer's original source code and documentation. It does **not** replace, modify, or relicense:
- Third-party NuGet dependencies (`CommunityToolkit.Mvvm`, `Microsoft.Data.Sqlite`, `Microsoft.Extensions.*`, `Microsoft.WindowsAppSDK`, `PdfPig`, `MetadataExtractor`, `xunit`, etc.) or Microsoft SDK / runtime terms — governed separately under [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- Separately licensed local AI runtimes or model weights (such as Ollama or Gemma models).
- External cloud AI provider services (`OpenAI`, `Anthropic`, `Google Gemini`) and their user-account terms.
- User-owned files inspected, staged, moved, or renamed by the application.

## Practical Obligations Under Apache-2.0

1. **Keep License & Dependency Notices:** Future source trees, portable ZIP archives, and installer bundles must distribute both [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) cleanly alongside deliverables. *(Note: existing pre-license `v0.9.0-rc.1`, `v0.9.0-rc.2`, and `v0.9.0-rc.3` archives pre-dated the root `LICENSE` file and must not be redistributed as licensed release bundles; future candidates must be built cleanly after review.)*
2. **Preserve Attribution & Modification Notices:** Redistributors of modified versions must keep existing copyright, patent, trademark, and attribution notices intact (`Apache-2.0` Section 4c) and carry prominent notices stating that files were changed (Section 4b).
3. **Preserve `NOTICE` (If Added Later):** If a project `NOTICE` file is introduced in the future, human-readable attribution copies must accompany distributions (Section 4d).
4. **No Warranty / Liability Disclaimer:** Code and documentation are provided `"AS IS"` without warranties (`Apache-2.0` Sections 7–8).

---

## Historical Context: Considered Alternatives

| Alternative | Why Not Selected |
| :--- | :--- |
| **MIT License** | Simpler short text and permissive, but lacks an explicit contributor patent grant and patent retaliation protection. |
| **No License / All Rights Reserved** | Blocks community contributions, forks with redistribution rights, and clear downstream usage expectations. |
