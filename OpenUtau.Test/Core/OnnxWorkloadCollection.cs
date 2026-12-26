using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    // OnnxWorkloadTest clears the registry and expects the default GPU filter. Run its
    // collection apart from the embedding tests that read the registry or replace the filter.
    [CollectionDefinition(nameof(OnnxWorkloadRegistry), DisableParallelization = true)]
    public sealed class OnnxWorkloadCollection { }
}
