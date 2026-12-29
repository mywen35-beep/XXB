# Third-Party Notices

The application binary includes the following third-party components and model
assets. The `third-party/` directory is copied beside the application in both
build output and publish output.

| Component | Version / files | License |
| --- | --- | --- |
| PaddleOCR PP-OCRv6 detection and recognition models and character dictionary | Bundled files under `assets/local/ocr/`; Copyright (c) 2016 PaddlePaddle Authors | Apache-2.0 |
| OpenCvSharp4.Windows, including its Windows runtime dependencies | 4.13.0.20261107; Copyright 2008-2026 OpenCvSharp contributors | Apache-2.0 |
| Microsoft.ML.OnnxRuntime.DirectML | 1.24.4 | MIT; see `third-party/ONNX-Runtime-LICENSE.txt` |
| Microsoft.AI.DirectML | 1.15.4 | Microsoft DirectML license terms; see `third-party/DirectML-LICENSE.txt` |
| Mozilla Firefox drag cursors | `grab.cur` and `grabbing.cur`, distributed as `ReorderGrab.cur` and `ReorderGrabbing.cur` | [MPL-2.0](https://www.mozilla.org/MPL/2.0/) |

The ONNX Runtime package's bundled third-party notices are in
`third-party/ONNX-Runtime-ThirdPartyNotices.txt`. DirectML's code license and
bundled third-party notices are in `third-party/DirectML-LICENSE-CODE.txt` and
`third-party/DirectML-ThirdPartyNotices.txt`.

The full Apache-2.0 license text for PaddleOCR and OpenCvSharp is in
`third-party/Apache-2.0.txt`.

Upstream project references:

- PaddleOCR: <https://github.com/PaddlePaddle/PaddleOCR>
- OpenCvSharp: <https://github.com/shimat/opencvsharp>
- ONNX Runtime: <https://github.com/microsoft/onnxruntime>
- DirectML: <https://aka.ms/DirectML>
- [Mozilla Firefox cursor sources](https://github.com/mozilla/gecko-dev/tree/5836a062726f715fda621338a17b51aff30d0a8c/widget/windows/res)
