# GuyanwuMic · 顾炎武数字人麦克风客户端

**English** | [中文](#中文)

Hands-free Windows microphone client for the [Gu Yanwu Digital Human](https://github.com/wanghualoong/guyanwu-digital-human). It detects speech locally with Silero VAD, uploads each finished utterance to the gateway's `/voice_in` (ASR → RAG → TTS happen on the gateway), and calls `/interrupt` the moment the user starts speaking so the avatar stops its current answer (barge-in). It can also relay subtitle/audio frames to an Unreal Engine client over a local WebSocket.

## Features
- Microphone selection (works with AEC microphones)
- Start / Stop listening
- Automatic turn-taking: no push-to-talk; Silero VAD v5 (same model/params as the LiveTalking web front end)
- Barge-in: speaking interrupts the current answer
- Adjustable sensitivity (VAD `positiveSpeechThreshold`, default 0.6)
- Log window and optional subtitle window; UE relay (`UeRelayServer.cs`)

## Requirements
- .NET 8 SDK to build (https://dotnet.microsoft.com/download)
- NuGet (restored automatically): `NAudio 2.2.1`, `Microsoft.ML.OnnxRuntime 1.19.2`
- `silero_vad_v5.onnx` (bundled)

## Build a self-contained single-file exe
```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
Output: `bin\Release\net8.0-windows\win-x64\publish\GuyanwuMic.exe` + `silero_vad_v5.onnx` (keep them in the same folder). GitHub Actions (`.github/workflows/build.yml`) builds and publishes the exe on every push to `main`.

## Usage
1. Pick your microphone.
2. Set **Gateway URL** to your gateway, e.g. `http://<GATEWAY_HOST>:9890` (default `http://127.0.0.1:9890`).
3. Click **▶ Start** and just talk; click **■ Stop** to end.

## Protocol
- Audio: 16 kHz / mono / 16-bit PCM WAV, one utterance per request
- Upload: `POST {gateway}/voice_in`, multipart field `file`
- Interrupt: `POST {gateway}/interrupt`
- The gateway pushes `user` (transcript) / `bot` (answer + audio URL) / `interrupt` events to UE via `ws://{gateway}/ue_ws`

## License
[Apache License 2.0](LICENSE). Silero VAD model © Silero Team (MIT).

---

<a id="中文"></a>
# 中文

[English](#guyanwumic--顾炎武数字人麦克风客户端) | **中文**

[顾炎武数字人](https://github.com/wanghualoong/guyanwu-digital-human) 的 Windows 免按键麦克风客户端：本机 Silero VAD 断句，每说完一句就整句上传网关 `/voice_in`（ASR→RAG→TTS 都在网关完成）；用户一开口即调 `/interrupt` 打断数字人当前回答。也可通过本地 WebSocket 把字幕/音频帧转发给 Unreal Engine。

## 功能
- 选择麦克风设备（支持 AEC 麦克风）
- 开始 / 停止监听
- 自动对话：无需按键，Silero VAD v5（与 LiveTalking 前端同款模型/参数）
- 打断（barge-in）：一开口即停播当前回答
- 灵敏度可调（VAD `positiveSpeechThreshold`，默认 0.6）
- 日志窗、可选字幕窗；UE 转发（`UeRelayServer.cs`）

## 依赖
- 构建需 .NET 8 SDK
- NuGet（自动还原）：`NAudio 2.2.1`、`Microsoft.ML.OnnxRuntime 1.19.2`
- `silero_vad_v5.onnx`（已随项目附带）

## 构建自包含单文件 exe
```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
产物：`bin\Release\net8.0-windows\win-x64\publish\GuyanwuMic.exe` + `silero_vad_v5.onnx`（放同一目录）。每次推送到 `main`，GitHub Actions 会自动编译并发布 exe。

## 使用
1. 选择麦克风。
2. 「网关地址」填你的网关，如 `http://<网关主机>:9890`（默认 `http://127.0.0.1:9890`）。
3. 点「▶ 开始」直接说话；点「■ 停止」结束。

## 协议
- 音频：16kHz / 单声道 / 16bit PCM WAV，每次一整句
- 上传：`POST {gateway}/voice_in`，multipart 字段名 `file`
- 打断：`POST {gateway}/interrupt`
- 网关经 `ws://{gateway}/ue_ws` 向 UE 推送 `user`（识别文本）/ `bot`（回答+音频URL）/ `interrupt` 事件

## 许可
[Apache License 2.0](LICENSE)。Silero VAD 模型版权归 Silero Team（MIT）。
