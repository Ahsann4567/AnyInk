# Third-party notices

AnyInk is licensed under the [MIT License](LICENSE). It uses the
following third-party components, each under its own license:

| Component | Version | License | Used for |
|---|---|---|---|
| [PDFtoImage](https://github.com/sungaila/PDFtoImage) | 5.2.1 | MIT | Rendering PDF pages to images |
| [PDFium](https://pdfium.googlesource.com/pdfium/) (via bblanchon.PDFium binaries) | 147.x | BSD-3-Clause / Apache-2.0 | Native PDF rendering engine |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | 3.119.x | MIT | Image handling for rendered pages |
| [Skia](https://skia.org/) | — | BSD-3-Clause | Native 2D graphics library |
| [Microsoft Fluent Emoji](https://github.com/microsoft/fluentui-emoji) | 3D PNG icons (resized to 192px) | MIT, Copyright (c) Microsoft Corporation | Subject shape 3D icons in the lazy AnyInk.SubjectShapes pack; full licence text in `shapes/icons/LICENSE-fluent-emoji.txt`, embedded in the pack DLL |
| [PdfSharpCore](https://github.com/ststeiger/PdfSharpCore) | 1.3.67 | MIT | Importing original PDF pages and drawing vector ink for annotated-PDF export |

Full license texts are available in each project's repository and in the
NuGet packages distributed with the build.
