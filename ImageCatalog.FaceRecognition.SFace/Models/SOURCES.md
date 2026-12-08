# OpenCV Zoo SFace 2021dec

- Reference file `face_recognition_sface_2021dec.onnx`, SFace loss with a MobileFaceNet backbone and ONNX conversion. [OpenCV Zoo model documentation](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface)
- SHA-256 `0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79`, size 38,696,353 bytes. Both come from the [official Git LFS pointer](https://github.com/opencv/opencv_zoo/blob/ba91a3b91d00d76e86540d4013f944bd6b514e39/models/face_recognition_sface/face_recognition_sface_2021dec.onnx).
- The model directory declares Apache License 2.0. That declaration does not establish a complete provenance or rights inventory for the training data or independently resolve conditions attached to the weights. [Upstream license](https://github.com/opencv/opencv_zoo/blob/main/models/face_recognition_sface/LICENSE)
- YuNet remains a separate detector with its own license and pinned weights. [OpenCV Zoo YuNet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet)
- The CPU session uses the same ONNX Runtime package and version as YuNet. [C# guide](https://onnxruntime.ai/docs/get-started/with-csharp.html) · [C# API](https://onnxruntime.ai/docs/api/csharp/api/) · [Execution providers](https://onnxruntime.ai/docs/execution-providers/) · [Versioned session source](https://github.com/microsoft/onnxruntime/blob/v1.23.2/csharp/src/Microsoft.ML.OnnxRuntime/InferenceSession.shared.cs)

The model is user-supplied. Standard builds and publications exclude SFace weights. The optional offline check is `dotnet run --project ImageCatalog.Tests -c Release -- --verify-local-sface /absolute/path/to/face_recognition_sface_2021dec.onnx`. Ordinary tests use a synthetic ONNX Identity graph.

The checker accepts an absolute filesystem path. The provider also accepts a relative path against an explicit absolute base. It rejects URLs and explicit UNC paths and initiates no HTTP traffic. The operating system may resolve a mount, a symbolic link or a mapped drive to network storage.

### Offline R2a metadata check

PowerShell

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --verify-local-sface 'C:\models\face_recognition_sface_2021dec.onnx'
```

Linux

```bash
dotnet run --project ImageCatalog.Tests -c Release -- --verify-local-sface /path/to/face_recognition_sface_2021dec.onnx
```

The check prints the load status and, on success, the names, kinds, element types, declared dimensions and symbolic dimensions exposed by the opened graph. Negative dimensions correspond to unknown sizes. The working-set delta is process-wide. The exit codes are 0 for successful inspection, 2 for missing configuration or file, 3 for an incompatible graph and 1 for other expected failures. No inference is performed. No official weights were supplied for the R2a verification.

References reviewed for this change include the [OpenCV Zoo reference wrapper](https://github.com/opencv/opencv_zoo/blob/main/models/face_recognition_sface/sface.py), the [OpenCV DNN face tutorial](https://docs.opencv.org/4.x/d0/dd4/tutorial_dnn_face.html), the [ONNX Runtime C# tutorial](https://onnxruntime.ai/docs/tutorials/csharp/basic_csharp.html) and version 1.23.2 of [InferenceSession](https://github.com/microsoft/onnxruntime/blob/v1.23.2/csharp/src/Microsoft.ML.OnnxRuntime/InferenceSession.shared.cs), [OrtValue](https://github.com/microsoft/onnxruntime/blob/v1.23.2/csharp/src/Microsoft.ML.OnnxRuntime/OrtValue.shared.cs) and [RunOptions](https://github.com/microsoft/onnxruntime/blob/v1.23.2/csharp/src/Microsoft.ML.OnnxRuntime/RunOptions.shared.cs). The inspected API provides `RunOptions.Terminate`. R2a keeps the reservation until the synchronous native call returns and does not rely on early native termination.
