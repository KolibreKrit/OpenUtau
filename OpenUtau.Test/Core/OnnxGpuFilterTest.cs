using System;
using System.Collections.Generic;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    // OnnxWorkloadTest clears the registry and expects the default GPU filter. Run its
    // collection apart from the embedding tests that read the registry or replace the filter.
    [CollectionDefinition(nameof(OnnxWorkloadRegistry), DisableParallelization = true)]
    public sealed class OnnxWorkloadCollection { }

    /// <summary>
    /// A host that runs OpenUtau inside its own process can't survive a GPU runner's native aborts, so it says which
    /// work may use which runner. What it refuses must run on the CPU without clearing the saved preference, since the
    /// host may share its preferences with the standalone OpenUtau.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class OnnxGpuFilterTest : IDisposable {
        readonly Func<string?, string, bool>? filter = Onnx.GpuFilter;
        readonly string runner = Preferences.Default.OnnxRunner;

        public void Dispose() {
            Onnx.GpuFilter = filter;
            Preferences.Default.OnnxRunner = runner;
        }

        static string Resolve(string preferred, string? workload,
                Dictionary<string, Preferences.OnnxWorkloadConfig>? own = null) =>
            Onnx.ResolveTarget(new[] { Onnx.CpuRunner, Onnx.WebGpuRunner, Onnx.DirectMlRunner },
                _ => new[] { new GpuInfo { deviceId = 0 } }, preferred, 0, own, workload, null).Runner;

        [Fact]
        public void OnlyTheWorkAndRunnerAllowedUseTheGpu() {
            Onnx.GpuFilter = (workload, gpu) => workload == "safe" && gpu == Onnx.WebGpuRunner;

            Assert.Equal(Onnx.WebGpuRunner, Resolve(Onnx.WebGpuRunner, "safe"));
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.WebGpuRunner, "other"));
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.WebGpuRunner, null));
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.DirectMlRunner, "safe"));
            // The filter allows a runner. The preferences choose it.
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.CpuRunner, "safe"));
        }

        [Fact]
        public void ARunnerChosenForOneWorkloadIsFilteredToo() {
            Onnx.GpuFilter = (workload, _) => workload == "safe";
            var own = new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                ["safe"] = new() { Enabled = true, Runner = Onnx.WebGpuRunner },
                ["other"] = new() { Enabled = true, Runner = Onnx.WebGpuRunner },
                ["directml"] = new() { Enabled = true, Runner = Onnx.DirectMlRunner },
            };

            Assert.Equal(Onnx.WebGpuRunner, Resolve(Onnx.CpuRunner, "safe", own));
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.CpuRunner, "other", own));
            Assert.Equal(Onnx.CpuRunner, Resolve(Onnx.CpuRunner, "directml", own));
        }

        [Fact]
        public void AFilterThatRefusesEverythingKeepsThePreferenceAndRunsOnTheCpu() {
            Preferences.Default.OnnxRunner = Onnx.WebGpuRunner;
            Onnx.GpuFilter = (_, _) => false;

            Assert.True(Onnx.IsCpuRunner());
            Assert.True(Onnx.IsCpuRunner("diffsinger.acoustic"));
            Assert.False(Onnx.IsWebGpuRunner());
            Assert.False(Onnx.IsDmlRunner());
            // Loading the preferences keeps the runner chosen in the standalone OpenUtau, even one this machine lacks.
            Assert.True(Onnx.KeepsRunnerPreference("NoSuchRunner"));
            Assert.Equal(Onnx.WebGpuRunner, Preferences.Default.OnnxRunner);
        }

        [Fact]
        public void WithoutAFilterAnUnavailableRunnerIsDropped() {
            Onnx.GpuFilter = null;

            Assert.Equal(Onnx.DirectMlRunner, Resolve(Onnx.DirectMlRunner, "other"));
            Assert.True(Onnx.KeepsRunnerPreference("CPU"));
            Assert.False(Onnx.KeepsRunnerPreference("NoSuchRunner"));
        }
    }
}
