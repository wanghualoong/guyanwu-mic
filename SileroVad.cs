using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace GuyanwuMic
{
    /// <summary>
    /// Silero VAD v5 封装。输入 512 采样(16kHz, 32ms)的一帧, 返回"有人说话"的概率。
    /// IO 与 ricky0123/vad-web(LiveTalking 前端用的同一库/同一模型)一致:
    ///   inputs : input[1,512] float, state[2,1,128] float, sr[1] int64=16000
    ///   outputs: output[1,1] float(概率), stateN[2,1,128] float(下一帧状态)
    /// </summary>
    public sealed class SileroVad : IDisposable
    {
        public const int SampleRate = 16000;
        public const int FrameSamples = 512;   // v5 在 16kHz 下的固定窗口

        private readonly InferenceSession _session;
        private float[] _state;                 // [2,1,128] 展平 = 256

        public SileroVad(string modelPath)
        {
            if (!File.Exists(modelPath))
                throw new FileNotFoundException("找不到 VAD 模型 silero_vad_v5.onnx", modelPath);
            var opts = new SessionOptions();
            opts.IntraOpNumThreads = 1;
            opts.InterOpNumThreads = 1;
            _session = new InferenceSession(modelPath, opts);
            ResetState();
        }

        public void ResetState()
        {
            _state = new float[2 * 1 * 128];
        }

        /// <summary>
        /// 预热: onnxruntime 首次 Run 有较重的初始化(可达数百 ms~1s)。
        /// 加载后空跑几帧, 让第一次真实推理是"热"的, 避免开始监听时丢掉首句开头。
        /// </summary>
        public void Warmup()
        {
            var zero = new float[FrameSamples];
            for (int i = 0; i < 8; i++) Predict(zero);
            ResetState();
        }

        /// <summary>喂一帧 512 采样(取值范围 [-1,1]), 返回说话概率 [0,1]。</summary>
        public float Predict(float[] frame)
        {
            if (frame.Length != FrameSamples)
                throw new ArgumentException("frame 必须是 512 采样");

            var input = new DenseTensor<float>(frame, new[] { 1, FrameSamples });
            var state = new DenseTensor<float>(_state, new[] { 2, 1, 128 });
            var sr = new DenseTensor<long>(new long[] { SampleRate }, new[] { 1 });

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input", input),
                NamedOnnxValue.CreateFromTensor("state", state),
                NamedOnnxValue.CreateFromTensor("sr", sr),
            };

            using var results = _session.Run(inputs);
            float prob = 0f;
            foreach (var r in results)
            {
                if (r.Name == "output")
                    prob = r.AsTensor<float>().ToDenseTensor().Buffer.Span[0];
                else if (r.Name == "stateN")
                    _state = r.AsTensor<float>().ToDenseTensor().Buffer.ToArray();
            }
            // 数值守卫: 状态一旦漂成 NaN/Inf, prob 会恒为 NaN → 上层 prob>=阈值 恒 false → 永久"听不到"
            // (且帧仍在流动, 看门狗按帧计数发现不了)。此处发现即清零状态并返回静音, 下一帧自愈。
            if (float.IsNaN(prob) || float.IsInfinity(prob)) { ResetState(); return 0f; }
            return prob;
        }

        public void Dispose() => _session.Dispose();
    }
}
