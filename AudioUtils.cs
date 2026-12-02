using System;
using System.IO;

namespace GuyanwuMic
{
    /// <summary>PCM/WAV 小工具: 16bit mono 16kHz。</summary>
    public static class AudioUtils
    {
        /// <summary>把 16bit PCM 采样(short) 打包成一段标准 WAV 字节(16kHz/mono/16bit)。</summary>
        public static byte[] BuildWav(short[] samples, int sampleRate = 16000)
        {
            int dataBytes = samples.Length * 2;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            // RIFF header
            w.Write(new[] { 'R', 'I', 'F', 'F' });
            w.Write(36 + dataBytes);
            w.Write(new[] { 'W', 'A', 'V', 'E' });
            // fmt chunk
            w.Write(new[] { 'f', 'm', 't', ' ' });
            w.Write(16);                       // PCM fmt chunk size
            w.Write((short)1);                 // PCM
            w.Write((short)1);                 // mono
            w.Write(sampleRate);
            w.Write(sampleRate * 2);           // byte rate = sr * channels * bytes/sample
            w.Write((short)2);                 // block align
            w.Write((short)16);                // bits per sample
            // data chunk
            w.Write(new[] { 'd', 'a', 't', 'a' });
            w.Write(dataBytes);
            foreach (var s in samples) w.Write(s);
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>16bit PCM 字节(小端) → float[-1,1]。</summary>
        public static float ToFloat(short s) => Math.Max(-1f, Math.Min(1f, s / 32768f));
    }
}
