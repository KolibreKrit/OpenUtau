using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.DawIntegration {
    /// <summary>
    /// Saves run through <see cref="DocManager"/> with a plugin connected, as File > Save and
    /// Save As run them. A folder that doesn't exist stands in for one that can't be written to.
    /// </summary>
    [Collection(DawIntegrationCollection.Name)]
    public class DawSaveTest : IDisposable {
        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly string directory;
        private readonly DawTestPlugin plugin;
        private readonly ProjectDoc previousProject;
        private readonly string previousRecoveryPath;
        private DawManager? manager;
        private DateTime now = T0;

        public DawSaveTest() {
            directory = Path.Combine(Path.GetTempPath(), "OpenUtauDawSaveTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            plugin = DawTestPlugin.Start("SavePlugin", Path.Combine(directory, "discovery"));
            previousProject = DocManager.Inst.ProjectDoc;
            previousRecoveryPath = Preferences.Default.RecoveryPath;
        }

        public void Dispose() {
            manager?.Dispose();
            plugin.Dispose();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(previousProject));
            // A save that works clears the recovery file OpenUtau offers at startup.
            Preferences.Default.RecoveryPath = previousRecoveryPath;
            try {
                Directory.Delete(directory, recursive: true);
            } catch (Exception) {
                // A leftover temp directory is not worth failing a test over.
            }
        }

        /// <summary>A saved project, open in OpenUtau, with a plugin connected. Connecting subscribes the manager to every command.</summary>
        private async Task<DawManager> ConnectSavedProjectAsync(string path) {
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(MutableProjectBridge.FromMutable(Format.Ustx.Create())));
            Assert.True(DocManager.Inst.SaveProject(path));
            manager = new DawManager(null) {
                UseTimerPump = false,
                NowUtc = () => now,
            };
            await manager.ConnectAsync(plugin.Advertisement);
            return manager;
        }

        [Fact]
        public async Task FailedSaveAsSendsNothing() {
            string savedPath = Path.Combine(directory, "song.ustx");
            var openutau = await ConnectSavedProjectAsync(savedPath);
            int before = plugin.Received.Count;
            int projectInfos = plugin.Received.Count(kind => kind == DawMessageKind.UpdateProjectInfo);

            Assert.False(DocManager.Inst.SaveProject(Path.Combine(directory, "missing", "renamed.ustx")));

            Assert.False(openutau.Scheduler.HasPending);
            Assert.Equal(savedPath, DocManager.Inst.ProjectDoc.FilePath);

            // Save writes the file the plugin already knows, which changes only the project info.
            Assert.True(DocManager.Inst.SaveProject());
            now += DawSyncScheduler.DefaultSlowDebounce;
            await openutau.PumpOnceAsync();
            await plugin.WaitForCountAsync(DawMessageKind.UpdateProjectInfo, projectInfos + 1);

            Assert.Equal(new[] { DawMessageKind.UpdateProjectInfo }, plugin.Received.Skip(before).ToArray());
        }
    }
}
