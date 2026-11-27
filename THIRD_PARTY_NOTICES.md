# Third-Party Notices

AI File Organizer uses the following third-party NuGet packages (resolved in Phases 2–3):

| Package | Version | License | Purpose |
| :--- | :--- | :--- | :--- |
| `Microsoft.WindowsAppSDK` | `2.7.0` | Microsoft Software License Terms | WinUI 3 controls, Mica backdrop, desktop storage pickers |
| `Microsoft.Windows.SDK.BuildTools` | `10.0.28000.2957` | Microsoft Software License Terms | Windows SDK metadata and WinUI build tooling |
| `CommunityToolkit.Mvvm` | `8.4.2` | MIT | Observable ViewModel & command source generation |
| `Microsoft.Extensions.DependencyInjection` / `.Abstractions` | `11.0.0` | MIT | Dependency injection container |
| `Microsoft.Data.Sqlite` | `11.0.0` | MIT | Parameterized SQLite database access (`SQLitePCLRaw` / SQLite native engine) |
| `System.Security.Cryptography.ProtectedData` | `11.0.0` | MIT | Windows DPAPI (`CurrentUser`) secret encryption for cloud API keys |
| `PdfPig` (`UglyToad.PdfPig`) | `0.1.16` | Apache-2.0 | Bounded PDF text and metadata extraction |
| `DocumentFormat.OpenXml` | `3.5.1` | MIT | Bounded OOXML (`.docx`, `.xlsx`, `.pptx`) extraction |
| `MetadataExtractor` | `2.9.3` | Apache-2.0 | Raster image dimensions and EXIF metadata (with GPS stripped) |
| `Microsoft.NET.Test.Sdk` | `18.12.0` | MIT | Automated test execution host |
| `xunit` | `2.9.3` | Apache-2.0 | Unit and integration test framework |
| `xunit.runner.visualstudio` | `3.1.5` | Apache-2.0 | VSTest adapter for xUnit |

Note: Avoided LGPL-licensed media metadata libraries in Phase 3 by implementing a bounded native-C# container header reader alongside the Apache-2.0 / MIT stack above.
