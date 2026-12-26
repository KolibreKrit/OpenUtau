using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Core;

namespace OpenUtau.App.Embedding {
    /// <summary>
    /// Which machine learning work may use the GPU in the application's process, where a runner's native abort would
    /// end the application. Only what EmbeddedRunnersLiveTest has run is here, and the preferences still have to choose
    /// the GPU for it. The rest runs on the CPU: the runners of Windows and Linux, a Mac without Apple Silicon, and
    /// the work whose models that test doesn't have.
    /// </summary>
    public static class EmbeddedRunners {
        /// <summary>The ONNX Runtime whose built-in WebGPU was run. Run EmbeddedRunnersLiveTest again before changing
        /// it; until then another version stays on the CPU.</summary>
        public const string VerifiedRuntime = "1.31.0";

        /// <summary>The workloads that were run on it.</summary>
        public static readonly IReadOnlyCollection<string> VerifiedWorkloads = new HashSet<string> {
            "diffsinger.acoustic",
            "diffsinger.pitch",
            "diffsinger.variance",
            "diffsinger.vocoder",
            "hifisampler",
        };

        static readonly Lazy<bool> verifiedHost = new(() =>
            OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            && OrtEnv.Instance().GetVersionString() == VerifiedRuntime);

        public static bool Allows(string? workloadId, string runner) =>
            runner == Onnx.WebGpuRunner && workloadId != null && VerifiedWorkloads.Contains(workloadId)
            && verifiedHost.Value;
    }
}
