using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DynamicIsland.App.Services
{
    public sealed class SpeakerVoiceprint
    {
        public int SampleCount { get; set; }
        public double[] Embedding { get; set; } = Array.Empty<double>();
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed record SpeakerVerificationResult(
        bool IsAccepted,
        double Similarity,
        string Reason
    );

    /// <summary>
    /// Lightweight, CPU-only local speaker verification using MFCC + pitch acoustic embeddings.
    /// Stores the enrolled voiceprint in %LOCALAPPDATA%\LARA\speaker_voiceprint.json (out of git).
    /// </summary>
    public sealed class SpeakerVerificationService
    {
        public const double DefaultSimilarityThreshold = 0.80;
        public const int RequiredEnrollmentSamples = 2;

        private static readonly Lazy<SpeakerVerificationService> _lazy = new(() => new SpeakerVerificationService());
        public static SpeakerVerificationService Instance => _lazy.Value;

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly string _filePath;
        private readonly object _lock = new();
        private SpeakerVoiceprint? _enrolled;
        private readonly List<double[]> _pendingSamples = new();
        private bool _isEnrolling;

        private SpeakerVerificationService()
            : this(AppPaths.SpeakerVoiceprintFilePath)
        {
        }

        public SpeakerVerificationService(string filePath)
        {
            _filePath = filePath;
            _enrolled = LoadInternal();
        }

        public bool IsEnrolled
        {
            get { lock (_lock) return _enrolled != null && _enrolled.Embedding.Length > 0; }
        }

        public bool IsEnrolling
        {
            get { lock (_lock) return _isEnrolling; }
        }

        public int PendingSampleCount
        {
            get { lock (_lock) return _pendingSamples.Count; }
        }

        public void BeginEnrollment()
        {
            lock (_lock)
            {
                _pendingSamples.Clear();
                _isEnrolling = true;
            }
        }

        public void CancelEnrollment()
        {
            lock (_lock)
            {
                _pendingSamples.Clear();
                _isEnrolling = false;
            }
        }

        public void ClearEnrollment()
        {
            lock (_lock)
            {
                _pendingSamples.Clear();
                _isEnrolling = false;
                _enrolled = null;
                try
                {
                    if (File.Exists(_filePath)) File.Delete(_filePath);
                }
                catch { }
            }
        }

        public (bool Added, bool Completed, int CurrentCount, int RequiredCount) AddEnrollmentSample(byte[] pcmBytes)
        {
            var emb = ExtractVoiceprintEmbedding(pcmBytes);
            if (emb == null)
            {
                lock (_lock) return (false, false, _pendingSamples.Count, RequiredEnrollmentSamples);
            }

            lock (_lock)
            {
                _pendingSamples.Add(emb);
                int count = _pendingSamples.Count;
                if (count >= RequiredEnrollmentSamples)
                {
                    var avg = AverageAndNormalize(_pendingSamples);
                    _enrolled = new SpeakerVoiceprint
                    {
                        SampleCount = count,
                        Embedding = avg,
                        UpdatedUtc = DateTime.UtcNow
                    };
                    _pendingSamples.Clear();
                    _isEnrolling = false;
                    SaveInternal(_enrolled);
                    return (true, true, count, RequiredEnrollmentSamples);
                }

                return (true, false, count, RequiredEnrollmentSamples);
            }
        }

        public bool EnrollFromSamples(IEnumerable<byte[]> samples)
        {
            var embeddings = new List<double[]>();
            foreach (var pcm in samples)
            {
                var emb = ExtractVoiceprintEmbedding(pcm);
                if (emb != null) embeddings.Add(emb);
            }

            if (embeddings.Count == 0) return false;

            lock (_lock)
            {
                _enrolled = new SpeakerVoiceprint
                {
                    SampleCount = embeddings.Count,
                    Embedding = AverageAndNormalize(embeddings),
                    UpdatedUtc = DateTime.UtcNow
                };
                _pendingSamples.Clear();
                _isEnrolling = false;
                SaveInternal(_enrolled);
                return true;
            }
        }

        public SpeakerVerificationResult Verify(
            byte[] pcmBytes,
            bool verificationEnabled,
            double threshold = DefaultSimilarityThreshold)
        {
            if (!verificationEnabled)
            {
                return new SpeakerVerificationResult(true, 1.0, "disabled");
            }

            double[]? target;
            lock (_lock)
            {
                if (_enrolled == null || _enrolled.Embedding.Length == 0)
                {
                    return new SpeakerVerificationResult(true, 1.0, "not_enrolled");
                }
                target = _enrolled.Embedding;
            }

            var candidate = ExtractVoiceprintEmbedding(pcmBytes);
            if (candidate == null || candidate.Length != target.Length)
            {
                return new SpeakerVerificationResult(false, 0.0, "insufficient_voiced_audio");
            }

            double sim = CosineSimilarity(target, candidate);
            bool accepted = sim >= threshold;
            return new SpeakerVerificationResult(
                accepted,
                sim,
                accepted ? "accepted" : "speaker_mismatch");
        }

        public static double CosineSimilarity(double[] a, double[] b)
        {
            if (a.Length != b.Length || a.Length == 0) return 0.0;
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                na += a[i] * a[i];
                nb += b[i] * b[i];
            }
            if (na <= 1e-12 || nb <= 1e-12) return 0.0;
            return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
        }

        private static double[] AverageAndNormalize(IReadOnlyList<double[]> vectors)
        {
            int dim = vectors[0].Length;
            var avg = new double[dim];
            foreach (var v in vectors)
            {
                for (int i = 0; i < dim; i++) avg[i] += v[i];
            }
            double norm = 0;
            for (int i = 0; i < dim; i++)
            {
                avg[i] /= vectors.Count;
                norm += avg[i] * avg[i];
            }
            norm = Math.Sqrt(norm);
            if (norm > 1e-12)
            {
                for (int i = 0; i < dim; i++) avg[i] /= norm;
            }
            return avg;
        }

        /// <summary>
        /// Extracts a 30-dimensional volume-invariant speaker embedding (13 MFCC means + 13 MFCC stds +
        /// spectral centroid/rolloff + F0 pitch mean/std) from 16kHz 16-bit mono PCM audio on CPU.
        /// </summary>
        public static double[]? ExtractVoiceprintEmbedding(byte[] pcmBytes)
        {
            if (pcmBytes == null || pcmBytes.Length < 3200) return null; // < 100ms

            int sampleCount = pcmBytes.Length / 2;
            var samples = new double[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short s = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                samples[i] = s / 32768.0;
            }

            const int frameSize = 400; // 25ms @ 16kHz
            const int hopSize = 160;   // 10ms hop
            const int fftSize = 512;
            const int numMels = 20;
            const int numMfcc = 13;

            int frameCount = (sampleCount - frameSize) / hopSize + 1;
            if (frameCount < 4) return null;

            var frameRms = new double[frameCount];
            double maxRms = 0;
            for (int f = 0; f < frameCount; f++)
            {
                int start = f * hopSize;
                double sumSq = 0;
                for (int i = 0; i < frameSize; i++)
                {
                    double x = samples[start + i];
                    sumSq += x * x;
                }
                double rms = Math.Sqrt(sumSq / frameSize);
                frameRms[f] = rms;
                if (rms > maxRms) maxRms = rms;
            }

            double voicedGate = Math.Max(0.004, maxRms * 0.12);
            var hamming = BuildHamming(frameSize);
            var melFilters = GetMelFilterbank(fftSize, 16000, numMels, 100.0, 7600.0);

            var mfccFrames = new List<double[]>();
            var centroids = new List<double>();
            var rolloffs = new List<double>();
            var pitches = new List<double>();

            var re = new double[fftSize];
            var im = new double[fftSize];
            var power = new double[fftSize / 2 + 1];
            var logMel = new double[numMels];

            for (int f = 0; f < frameCount; f++)
            {
                if (frameRms[f] < voicedGate) continue;

                int start = f * hopSize;
                Array.Clear(re, 0, fftSize);
                Array.Clear(im, 0, fftSize);

                double prev = start > 0 ? samples[start - 1] : 0.0;
                for (int i = 0; i < frameSize; i++)
                {
                    double cur = samples[start + i];
                    re[i] = (cur - 0.97 * prev) * hamming[i];
                    prev = cur;
                }

                FftInPlace(re, im);

                double totalPow = 0;
                double weightedFreq = 0;
                for (int k = 0; k <= fftSize / 2; k++)
                {
                    double p = (re[k] * re[k] + im[k] * im[k]) / fftSize;
                    power[k] = p;
                    totalPow += p;
                    weightedFreq += k * p;
                }

                double centroid = totalPow > 1e-12 ? (weightedFreq / totalPow) / (fftSize / 2.0) : 0.0;
                centroids.Add(centroid);

                double cum = 0;
                double targetPow = totalPow * 0.85;
                int rollBin = fftSize / 2;
                for (int k = 0; k <= fftSize / 2; k++)
                {
                    cum += power[k];
                    if (cum >= targetPow)
                    {
                        rollBin = k;
                        break;
                    }
                }
                rolloffs.Add(rollBin / (fftSize / 2.0));

                for (int m = 0; m < numMels; m++)
                {
                    double energy = 1e-10;
                    var filter = melFilters[m];
                    for (int k = 0; k <= fftSize / 2; k++)
                    {
                        energy += power[k] * filter[k];
                    }
                    logMel[m] = Math.Log(energy);
                }

                // DCT-II for C1..C13 (skipping C0 so volume does not skew the vector)
                var mfcc = new double[numMfcc];
                for (int c = 1; c <= numMfcc; c++)
                {
                    double sum = 0;
                    for (int m = 0; m < numMels; m++)
                    {
                        sum += logMel[m] * Math.Cos(Math.PI * c * (m + 0.5) / numMels);
                    }
                    mfcc[c - 1] = sum;
                }
                mfccFrames.Add(mfcc);

                double f0 = EstimatePitchHz(samples, start, frameSize);
                if (f0 > 0) pitches.Add(f0 / 350.0);
            }

            if (mfccFrames.Count < 4) return null;

            const int dim = (numMfcc * 2) + 4; // 30 dims
            var vec = new double[dim];

            for (int c = 0; c < numMfcc; c++)
            {
                double mean = mfccFrames.Average(fr => fr[c]);
                double variance = mfccFrames.Average(fr => { double d = fr[c] - mean; return d * d; });
                vec[c] = mean;
                vec[numMfcc + c] = Math.Sqrt(variance);
            }

            vec[numMfcc * 2] = centroids.Average() * 5.0;
            vec[numMfcc * 2 + 1] = rolloffs.Average() * 5.0;

            if (pitches.Count > 0)
            {
                double pMean = pitches.Average();
                double pVar = pitches.Average(p => { double d = p - pMean; return d * d; });
                vec[numMfcc * 2 + 2] = pMean * 6.0;
                vec[numMfcc * 2 + 3] = Math.Sqrt(pVar) * 6.0;
            }

            double norm = Math.Sqrt(vec.Sum(v => v * v));
            if (norm <= 1e-12) return null;
            for (int i = 0; i < dim; i++) vec[i] /= norm;
            return vec;
        }

        private static double EstimatePitchHz(double[] samples, int start, int frameSize)
        {
            // 16kHz: lag 45 (~355 Hz) to lag 228 (~70 Hz)
            const int minLag = 45;
            const int maxLag = 228;
            if (start + frameSize + maxLag >= samples.Length) return 0;

            double r0 = 0;
            for (int i = 0; i < frameSize; i++)
            {
                double x = samples[start + i];
                r0 += x * x;
            }
            if (r0 < 1e-6) return 0;

            int bestLag = 0;
            double bestCorr = 0.35; // require periodic voiced correlation
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double r = 0;
                for (int i = 0; i < frameSize; i++)
                {
                    r += samples[start + i] * samples[start + i + lag];
                }
                double normCorr = r / r0;
                if (normCorr > bestCorr)
                {
                    bestCorr = normCorr;
                    bestLag = lag;
                }
            }

            return bestLag > 0 ? 16000.0 / bestLag : 0.0;
        }

        private static double[] BuildHamming(int size)
        {
            var w = new double[size];
            for (int i = 0; i < size; i++)
            {
                w[i] = 0.54 - 0.46 * Math.Cos(2.0 * Math.PI * i / (size - 1));
            }
            return w;
        }

        private static double[][] GetMelFilterbank(int fftSize, int sampleRate, int numMels, double fMin, double fMax)
        {
            static double HzToMel(double hz) => 2595.0 * Math.Log10(1.0 + hz / 700.0);
            static double MelToHz(double mel) => 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);

            double melMin = HzToMel(fMin);
            double melMax = HzToMel(fMax);
            var binPoints = new int[numMels + 2];
            for (int i = 0; i < numMels + 2; i++)
            {
                double mel = melMin + (melMax - melMin) * i / (numMels + 1);
                double hz = MelToHz(mel);
                binPoints[i] = (int)Math.Floor((fftSize + 1) * hz / sampleRate);
            }

            int bins = fftSize / 2 + 1;
            var filters = new double[numMels][];
            for (int m = 0; m < numMels; m++)
            {
                filters[m] = new double[bins];
                int left = binPoints[m];
                int center = binPoints[m + 1];
                int right = binPoints[m + 2];

                for (int k = left; k < center && k < bins; k++)
                {
                    if (k >= 0 && center > left)
                        filters[m][k] = (double)(k - left) / (center - left);
                }
                for (int k = center; k <= right && k < bins; k++)
                {
                    if (k >= 0 && right > center)
                        filters[m][k] = (double)(right - k) / (right - center);
                }
            }
            return filters;
        }

        private static void FftInPlace(double[] re, double[] im)
        {
            int n = re.Length;
            int j = 0;
            for (int i = 0; i < n; i++)
            {
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
                int m = n >> 1;
                while (m >= 1 && j >= m)
                {
                    j -= m;
                    m >>= 1;
                }
                j += m;
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wLenRe = Math.Cos(ang);
                double wLenIm = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double wRe = 1.0, wIm = 0.0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int u = i + k;
                        int v = u + len / 2;
                        double tRe = re[v] * wRe - im[v] * wIm;
                        double tIm = re[v] * wIm + im[v] * wRe;
                        re[v] = re[u] - tRe;
                        im[v] = im[u] - tIm;
                        re[u] += tRe;
                        im[u] += tIm;

                        double nextWRe = wRe * wLenRe - wIm * wLenIm;
                        wIm = wRe * wLenIm + wIm * wLenRe;
                        wRe = nextWRe;
                    }
                }
            }
        }

        private SpeakerVoiceprint? LoadInternal()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    return JsonSerializer.Deserialize<SpeakerVoiceprint>(File.ReadAllText(_filePath), JsonOptions);
                }
            }
            catch { }
            return null;
        }

        private void SaveInternal(SpeakerVoiceprint voiceprint)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(_filePath, JsonSerializer.Serialize(voiceprint, JsonOptions));
            }
            catch { }
        }
    }
}
