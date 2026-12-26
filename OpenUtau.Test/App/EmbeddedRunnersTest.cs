using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.Embedding;
using OpenUtau.Classic;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace OpenUtau.Test.App {
    public class EmbeddedRunnersTest {
        [Fact]
        public void OnlyVerifiedWorkUsesAppleSiliconsWebGpu() {
            bool verifiedMac = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            // If this fails after an ONNX Runtime update, run EmbeddedRunnersLiveTest on it and move VerifiedRuntime.
            Assert.All(EmbeddedRunners.VerifiedWorkloads,
                workload => Assert.Equal(verifiedMac, EmbeddedRunners.Allows(workload, Onnx.WebGpuRunner)));
            foreach (var workload in new[] { "game", "hnsep", "rmvpe", "some", "vogen", "new.workload", null }) {
                Assert.False(EmbeddedRunners.Allows(workload, Onnx.WebGpuRunner));
            }
            foreach (var runner in new[] { Onnx.DirectMlRunner, Onnx.CudaRunner, Onnx.NnapiRunner }) {
                Assert.False(EmbeddedRunners.Allows("diffsinger.acoustic", runner));
            }
        }

        [Fact]
        public void EveryVerifiedWorkloadIsOneOpenUtauHas() {
            Assert.All(EmbeddedRunners.VerifiedWorkloads,
                workload => Assert.True(OnnxWorkloadRegistry.TryGet(workload, out _), workload));
        }
    }

    /// <summary>
    /// Runs each workload <see cref="EmbeddedRunners"/> allows on the GPU, at the same time and with its sessions closed
    /// and opened between, as pitch, rendering and memory clearing overlap in the piano roll. WORLDLINE-R2 runs
    /// HifiSampler's vocoder too, in a session of its own for each phrase, several at once. A native abort ends the
    /// test process. OPENUTAU_TEST_SINGERS holds DiffSinger voicebanks with pitch and variance models, best two or more,
    /// OPENUTAU_TEST_VOCODER the unpacked pc_nsf_hifigan package. OPENUTAU_TEST_SECONDS is how long it runs, 20 by default.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class EmbeddedRunnersLiveTest {
        [Fact]
        public async Task VerifiedWorkSurvivesRunningAtOnceOnTheGpuAndSoundsAsOnTheCpu() {
            string root = Environment.GetEnvironmentVariable("OPENUTAU_TEST_SINGERS");
            string vocoder = Environment.GetEnvironmentVariable("OPENUTAU_TEST_VOCODER");
            if (!Directory.Exists(root) || !Directory.Exists(vocoder)
                    || !EmbeddedRunners.Allows("diffsinger.acoustic", Onnx.WebGpuRunner)) {
                Assert.Skip("Set OPENUTAU_TEST_SINGERS and OPENUTAU_TEST_VOCODER, on a Mac with Apple Silicon.");
            }
            string package = Path.Combine(PathManager.Inst.DependencyPath, HifiVocoder.PackageId);
            Directory.CreateDirectory(PathManager.Inst.DependencyPath);
            Directory.CreateDirectory(PathManager.Inst.CachePath);
            Directory.CreateSymbolicLink(package, Path.GetFullPath(vocoder));
            string classicBank = Path.Combine(PathManager.Inst.CachePath, "classic-" + Guid.NewGuid());
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            double seconds = double.TryParse(Environment.GetEnvironmentVariable("OPENUTAU_TEST_SECONDS"), out var asked) ? asked : 20;
            var prefs = Preferences.Default;
            var fallbacks = new Fallbacks();
            var log = Log.Logger;
            var was = (prefs.AdditionalSingerPath, prefs.OnnxRunner, prefs.OnnxWorkloads, prefs.DiffSingerTensorCache, Onnx.GpuFilter);
            try {
                Log.Logger = new LoggerConfiguration().WriteTo.Sink(fallbacks).CreateLogger();
                prefs.AdditionalSingerPath = root;
                prefs.OnnxWorkloads = new();
                // Every run is the model's, not a result kept from the last.
                prefs.DiffSingerTensorCache = false;
                Onnx.GpuFilter = EmbeddedRunners.Allows;
                SingerManager.Inst.SearchAllSingers();
                var singers = SingerManager.Inst.Singers.Values.Where(s => s.SingerType == USingerType.DiffSinger).ToArray();
                Assert.NotEmpty(singers);
                foreach (var singer in singers) {
                    singer.EnsureLoaded();
                    Assert.True(singer.Loaded, string.Join("; ", singer.Errors));
                }
                var renderer = new DiffSingerRenderer();
                var phrases = Phrases(singers[0], renderer);
                ToolsManager.Inst.Initialize();
                var worldline = new WorldlineRenderer(version: 20);
                var classicPhrases = Phrases(ClassicBank(classicBank), worldline);

                prefs.OnnxRunner = Onnx.CpuRunner;
                var clock = Stopwatch.StartNew();
                var cpu = phrases.Select(phrase => Render(renderer, phrase)).ToArray();
                double cpuSeconds = clock.Elapsed.TotalSeconds;
                cpu = cpu.Concat(classicPhrases.Select(phrase => Render(worldline, phrase))).ToArray();
                singers[0].FreeMemory();
                prefs.OnnxRunner = Onnx.WebGpuRunner;
                Assert.All(EmbeddedRunners.VerifiedWorkloads, workload => Assert.True(Onnx.IsWebGpuRunner(workload), workload));
                Assert.True(Onnx.IsCpuRunner("rmvpe"));
                clock.Restart();
                var gpu = phrases.Select(phrase => Render(renderer, phrase)).ToArray();
                double gpuSeconds = clock.Elapsed.TotalSeconds;
                gpu = gpu.Concat(classicPhrases.Select(phrase => Render(worldline, phrase))).ToArray();
                // Newly opened sessions draw the same noise on either runner, so the two sing the same samples.
                var likeness = cpu.Zip(gpu, (c, g) => Level(c) - Level(c.Zip(g, (x, y) => x - y).ToArray())).ToArray();
                Assert.All(likeness, dB => Assert.True(dB > 40, $"{dB:0.0} dB"));

                var end = DateTime.UtcNow.AddSeconds(seconds);
                int renders = 0, classicRenders = 0, interrupted = 0, pitches = 0, syntheses = 0, clears = 0;
                Task Loop(Action<Random> step) => Task.Factory.StartNew(() => {
                    var random = new Random(Environment.CurrentManagedThreadId);
                    while (DateTime.UtcNow < end) step(random);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var loops = singers.SelectMany(singer => {
                    var sung = Phrases(singer, renderer);
                    return new[] {
                        Loop(random => {
                            try {
                                Render(renderer, sung[random.Next(sung.Length)]);
                                Interlocked.Increment(ref renders);
                            } catch (Exception e) when (e is NullReferenceException or ObjectDisposedException) {
                                // The memory was cleared between the render taking a session and running it.
                                Interlocked.Increment(ref interrupted);
                            }
                        }),
                        Loop(random => {
                            var pitch = renderer.LoadRenderedPitch(sung[random.Next(sung.Length)]);
                            Assert.All(pitch.tones, tone => Assert.True(float.IsFinite(tone)));
                            Interlocked.Increment(ref pitches);
                            Thread.Sleep(1500);
                        }),
                        Loop(random => {
                            Thread.Sleep(random.Next(8000, 15000));
                            singer.FreeMemory();
                            Interlocked.Increment(ref clears);
                        }),
                    };
                });
                // Each phrase has a loop of its own, as they share no cache file, and opens and closes a session each time.
                var classicLoops = classicPhrases.Take(3).Select(phrase => Loop(random => {
                    Level(Render(worldline, phrase));
                    Interlocked.Increment(ref classicRenders);
                    Thread.Sleep(random.Next(500, 1500));
                }));
                await Task.WhenAll(loops.Concat(classicLoops).Append(Loop(random => {
                    int frames = random.Next(20, 400);
                    var mel = Enumerable.Range(0, frames).Select(_ => Enumerable.Range(0, 128).Select(_ => -6f + random.NextSingle()).ToArray()).ToArray();
                    Level(HifiVocoder.Instance.Synthesize(mel, Enumerable.Repeat(220.0, frames).ToArray()));
                    Interlocked.Increment(ref syntheses);
                })).ToArray());
                TestContext.Current.SendDiagnosticMessage(
                    $"{singers.Length} voicebanks: {renders} renders, {interrupted} interrupted, {classicRenders} WORLDLINE-R2 renders, {pitches} pitches, {syntheses} syntheses, {clears} clears in {seconds} s. "
                    + $"The six phrases took {cpuSeconds:0.0} s on the CPU, {gpuSeconds:0.0} s on the GPU. "
                    + $"They differ by {-likeness.Min():0} dB at most.");
                Assert.Empty(fallbacks.Messages);
                Assert.True(renders > 0 && classicRenders > 0 && pitches > 0 && syntheses > 0 && clears > 0);
            } finally {
                Log.Logger = log;
                Directory.Delete(package);
                if (Directory.Exists(classicBank)) Directory.Delete(classicBank, true);
                (prefs.AdditionalSingerPath, prefs.OnnxRunner, prefs.OnnxWorkloads, prefs.DiffSingerTensorCache, Onnx.GpuFilter) = was;
            }
        }

        /// <summary>A session the GPU refuses runs on the CPU with only a warning to say so.</summary>
        sealed class Fallbacks : ILogEventSink {
            public ConcurrentQueue<string> Messages { get; } = new();
            public void Emit(LogEvent logEvent) {
                string message = logEvent.RenderMessage();
                if (message.Contains("falling back to CPU")) Messages.Enqueue($"{message} {logEvent.Exception?.Message}");
            }
        }

        /// <summary>A classic voicebank that sings "a" from a second of a steady tone.</summary>
        static ClassicSinger ClassicBank(string folder) {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "character.txt"), "name=Tone\n");
            File.WriteAllText(Path.Combine(folder, "oto.ini"), "a.wav=a,50,100,-800,60,20\n");
            OpenUtau.Core.Format.Wave.WriteMono16Wav(Path.Combine(folder, "a.wav"), Enumerable.Range(0, 44100).Select(i =>
                (float)Enumerable.Range(1, 12).Sum(k => 0.2 / k * Math.Sin(2 * Math.PI * 220 * k * i / 44100))).ToArray());
            var voicebank = new Voicebank { File = Path.Combine(folder, "character.txt"), BasePath = PathManager.Inst.CachePath };
            VoicebankLoader.LoadVoicebank(voicebank);
            var singer = new ClassicSinger(voicebank);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            return singer;
        }

        static float[] Render(IRenderer renderer, RenderPhrase phrase) {
            foreach (var kept in Directory.GetFiles(PathManager.Inst.CachePath, $"*-{phrase.hash:x16}*.wav")) File.Delete(kept);
            return renderer.Render(phrase, new Progress(phrase.phones.Length), 0, new CancellationTokenSource(), false).samples;
        }

        static double Level(float[] samples) {
            Assert.NotEmpty(samples);
            Assert.All(samples, sample => Assert.True(float.IsFinite(sample)));
            return 10 * Math.Log10(samples.Average(sample => (double)sample * sample) + 1e-12);
        }

        static RenderPhrase[] Phrases(USinger singer, IRenderer renderer) =>
            Enumerable.Range(0, 6).Select(i => Phrase(singer, renderer, 55 + 2 * i, 2 + 2 * i)).ToArray();

        static RenderPhrase Phrase(USinger singer, IRenderer renderer, int tone, int count) {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Renderer = renderer;
            var part = new UVoicePart { trackNo = 0, position = 0 };
            for (int i = 0; i < count; ++i) {
                var note = project.CreateNote(tone + i % 5, i * 240, 240);
                note.lyric = "a";
                part.notes.Add(note);
            }
            part.Duration = count * 240;
            project.parts.Add(part);
            string vowel = singer.Otos.Select(oto => oto.Alias).First(alias => alias == "a" || alias.EndsWith("/a"));
            return Assert.Single(TestPhrases.Build(project, track, part,
                part.notes.Select(note => TestPhrases.Raw(note, phoneme: vowel)).ToArray()));
        }
    }
}
