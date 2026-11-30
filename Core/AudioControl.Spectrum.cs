using System.Numerics;
using System.Runtime.InteropServices;

namespace Switchboard.Core;

public static partial class AudioControl
{
    /// <summary>
    /// Live frequency bands from the microphone. Opens a shared-mode capture on
    /// every active mic (alongside whatever app is recording, e.g. Wispr), and on
    /// each <see cref="Read"/> analyzes whichever mic is loudest right now. Band
    /// levels are 0..1, log-spaced from low (index 0) to high pitch, auto-gained
    /// so normal speech fills the range. Poll from one thread.
    /// </summary>
    public sealed class MicSpectrum : IDisposable
    {
        private const int FftSize = 2048;
        private const double LowHz = 110;
        private const double HighHz = 7000;
        private const double RangeDb = 34;       // band dB span from empty to full
        private const double GateDb = -68;       // bands below this read as silence

        private readonly List<Capture> _captures = [];
        private readonly float[] _bands;
        private readonly double[] _window = new double[FftSize];
        private readonly Complex[] _fft = new Complex[FftSize];
        private double _refDb = -30;

        public MicSpectrum(int bandCount)
        {
            _bands = new float[bandCount];
            for (var i = 0; i < FftSize; i++)
                _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            try
            {
                enumerator.EnumAudioEndpoints(DataFlowCapture, DeviceStateActive, out var collection);
                collection.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    try
                    {
                        collection.Item(i, out var device);
                        _captures.Add(new Capture(device));
                    }
                    catch
                    {
                        // Skip mics that refuse a shared capture.
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }

        /// <summary>Pulls new audio and returns the current band levels (0..1).</summary>
        public float[] Read()
        {
            Capture? loudest = null;
            var loudestRms = 0.0;
            foreach (var c in _captures)
            {
                c.Drain();
                var rms = c.Rms();
                if (rms > loudestRms) { loudestRms = rms; loudest = c; }
            }

            var target = new double[_bands.Length];
            if (loudest != null)
            {
                loudest.CopyLatest(_fft, _window);
                Fft(_fft);
                var binHz = loudest.SampleRate / (double)FftSize;
                var maxDb = double.MinValue;
                for (var b = 0; b < _bands.Length; b++)
                {
                    var lo = LowHz * Math.Pow(HighHz / LowHz, b / (double)_bands.Length);
                    var hi = LowHz * Math.Pow(HighHz / LowHz, (b + 1) / (double)_bands.Length);
                    var first = Math.Max(1, (int)(lo / binHz));
                    var last = Math.Max(first, (int)(hi / binHz));
                    var peak = 0.0;
                    for (var k = first; k <= last && k < FftSize / 2; k++)
                        peak = Math.Max(peak, _fft[k].Magnitude);
                    // Hann window halves amplitude; scale so a full-scale sine ≈ 0 dB.
                    var db = 20 * Math.Log10(Math.Max(peak * 4 / FftSize, 1e-9));
                    target[b] = db;
                    maxDb = Math.Max(maxDb, db);
                }

                // Auto-gain: the reference follows the loudest band up fast, down slowly.
                if (maxDb > GateDb)
                    _refDb = maxDb > _refDb ? maxDb : Math.Max(maxDb, _refDb - 0.15);
                _refDb = Math.Max(_refDb, GateDb + RangeDb * 0.6);

                for (var b = 0; b < _bands.Length; b++)
                    target[b] = target[b] < GateDb ? 0 : Math.Clamp((target[b] - (_refDb - RangeDb)) / RangeDb, 0, 1);
            }

            for (var b = 0; b < _bands.Length; b++)
            {
                var t = (float)target[b];
                var k = t > _bands[b] ? 0.65f : 0.22f;   // fast rise, slower fall
                _bands[b] += (t - _bands[b]) * k;
            }
            return _bands;
        }

        public void Dispose()
        {
            foreach (var c in _captures) c.Dispose();
            _captures.Clear();
        }

        private static void Fft(Complex[] a)
        {
            var n = a.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (a[i], a[j]) = (a[j], a[i]);
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len;
                var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
                for (var i = 0; i < n; i += len)
                {
                    var w = Complex.One;
                    for (var j = 0; j < len / 2; j++)
                    {
                        var u = a[i + j];
                        var v = a[i + j + len / 2] * w;
                        a[i + j] = u + v;
                        a[i + j + len / 2] = u - v;
                        w *= wl;
                    }
                }
            }
        }

        /// <summary>One mic's shared-mode capture stream, kept as a mono ring buffer.</summary>
        private sealed class Capture : IDisposable
        {
            private readonly IAudioClient _client;
            private readonly IAudioCaptureClient _capture;
            private readonly int _channels;
            private readonly bool _isFloat;
            private readonly int _bytesPerSample;
            private readonly float[] _ring = new float[FftSize];
            private int _pos;

            public int SampleRate { get; }

            public Capture(IMMDevice device)
            {
                var iid = typeof(IAudioClient).GUID;
                device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj);
                _client = (IAudioClient)obj;
                _client.GetMixFormat(out var fmt);
                try
                {
                    var tag = (ushort)Marshal.ReadInt16(fmt, 0);
                    _channels = Marshal.ReadInt16(fmt, 2);
                    SampleRate = Marshal.ReadInt32(fmt, 4);
                    var bits = Marshal.ReadInt16(fmt, 14);
                    _bytesPerSample = bits / 8;
                    _isFloat = tag == 3 || (tag == 0xFFFE && Marshal.ReadInt32(fmt, 24) == 3);
                    // Shared mode, 200 ms buffer, polled (no event callback).
                    _client.Initialize(0, 0, 2_000_000, 0, fmt, IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(fmt);
                }
                var cid = typeof(IAudioCaptureClient).GUID;
                _client.GetService(ref cid, out var cap);
                _capture = (IAudioCaptureClient)cap;
                _client.Start();
            }

            public void Drain()
            {
                try
                {
                    _capture.GetNextPacketSize(out var packet);
                    while (packet > 0)
                    {
                        _capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                        var silent = (flags & 0x2) != 0;
                        for (var f = 0; f < frames; f++)
                        {
                            float v = 0;
                            if (!silent)
                            {
                                var offset = f * _channels * _bytesPerSample;
                                v = _isFloat
                                    ? BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, offset))
                                    : _bytesPerSample == 2 ? Marshal.ReadInt16(data, offset) / 32768f
                                    : Marshal.ReadInt32(data, offset) / 2147483648f;
                            }
                            _ring[_pos] = v;
                            _pos = (_pos + 1) % FftSize;
                        }
                        _capture.ReleaseBuffer(frames);
                        _capture.GetNextPacketSize(out packet);
                    }
                }
                catch
                {
                    // Device unplugged mid-session; it just goes quiet.
                }
            }

            public double Rms()
            {
                double sum = 0;
                for (var i = FftSize / 2; i < FftSize; i++)
                {
                    var v = _ring[(_pos + i) % FftSize];
                    sum += v * v;
                }
                return Math.Sqrt(sum / (FftSize / 2));
            }

            public void CopyLatest(Complex[] dest, double[] window)
            {
                for (var i = 0; i < FftSize; i++)
                    dest[i] = new Complex(_ring[(_pos + i) % FftSize] * window[i], 0);
            }

            public void Dispose()
            {
                try { _client.Stop(); } catch { }
                Marshal.ReleaseComObject(_capture);
                Marshal.ReleaseComObject(_client);
            }
        }
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
