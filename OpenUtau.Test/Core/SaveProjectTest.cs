using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// An embedding host's saves, which <see cref="DocManager.SaveProject"/> finishes before it returns. A folder that
    /// doesn't exist stands in for one that can't be written to.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class SaveProjectTest : IDisposable {
        readonly string directory;
        readonly string savedPath;
        readonly string unwritablePath;
        readonly ProjectDoc previousProject;
        readonly bool previousHistory = DocManager.Inst.KeepsHistoryFiles;
        readonly string previousRecoveryPath;
        readonly Recorder recorder = new Recorder();

        sealed class Recorder : ICmdSubscriber {
            public readonly List<UCommand> Commands = new List<UCommand>();
            public void OnNext(UCommand cmd, bool isUndo) => Commands.Add(cmd);
        }

        public SaveProjectTest() {
            directory = Path.Combine(Path.GetTempPath(), "OpenUtauSaveTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            savedPath = Path.Combine(directory, "song.ustx");
            unwritablePath = Path.Combine(directory, "missing", "renamed.ustx");
            previousProject = DocManager.Inst.ProjectDoc;
            previousRecoveryPath = Preferences.Default.RecoveryPath;
            DocManager.Inst.KeepsHistoryFiles = false;
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(MutableProjectBridge.FromMutable(Format.Ustx.Create())));
            DocManager.Inst.AddSubscriber(recorder);
        }

        public void Dispose() {
            DocManager.Inst.RemoveSubscriber(recorder);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(previousProject));
            DocManager.Inst.KeepsHistoryFiles = previousHistory;
            Preferences.Default.RecoveryPath = previousRecoveryPath;
            try {
                Directory.Delete(directory, recursive: true);
            } catch (Exception) {
                // A leftover temp directory is not worth failing a test over.
            }
        }

        /// <summary>Save As with a path, or Save with an empty one. True if the file was written.</summary>
        static bool Save(string path) => DocManager.Inst.SaveProject(path);

        static void MakeEdit(string? name = null) => DocManager.Inst.ExecuteDocEdit(project => project with { Name = name ?? project.Name + " edited" });

        static ProjectDoc Project => DocManager.Inst.ProjectDoc;

        bool SaveWasPublished => recorder.Commands.Exists(cmd => cmd is SaveProjectNotification);

        [Fact]
        public void FailedSaveAsLeavesTheProjectWhereItWas() {
            Save(savedPath);
            MakeEdit();
            recorder.Commands.Clear();

            Assert.False(Save(unwritablePath));

            Assert.Equal(savedPath, Project.FilePath);
            Assert.True(Project.Saved);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.False(File.Exists(unwritablePath));
            // The error shows, and nothing hears of a save.
            Assert.Contains(recorder.Commands, cmd => cmd is ErrorMessageNotification);
            Assert.False(SaveWasPublished);

            // Save still writes the file the project came from.
            File.Delete(savedPath);
            Assert.True(Save(""));
            Assert.True(File.Exists(savedPath));
            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.True(SaveWasPublished);
        }

        [Fact]
        public void ASaveAfterUndoingEveryChangeLeavesNoneUnsaved() {
            Save(savedPath);
            MakeEdit();
            Assert.True(Save(""));
            DocManager.Inst.Undo();
            Assert.False(DocManager.Inst.ChangesSaved);

            Assert.True(Save(""));
            Assert.True(DocManager.Inst.ChangesSaved);

            DocManager.Inst.Redo();
            Assert.False(DocManager.Inst.ChangesSaved);
        }

        [Fact]
        public void FailedSaveKeepsChangesUnsaved() {
            Save(savedPath);
            MakeEdit();
            recorder.Commands.Clear();
            // The project's folder has gone, as with a removed drive.
            Directory.Delete(directory, recursive: true);

            Assert.False(Save(""));

            Assert.Equal(savedPath, Project.FilePath);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Contains(recorder.Commands, cmd => cmd is ErrorMessageNotification);
            Assert.False(SaveWasPublished);

            Directory.CreateDirectory(directory);
            Assert.True(Save(""));
            Assert.True(File.Exists(savedPath));
            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.True(SaveWasPublished);
        }

        [Fact]
        public void FailedFirstSaveLeavesTheProjectUntitled() {
            MakeEdit();

            Assert.False(Save(unwritablePath));

            Assert.Equal(string.Empty, Project.FilePath);
            Assert.False(Project.Saved);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.False(SaveWasPublished);

            Assert.True(Save(savedPath));
            Assert.Equal(savedPath, Project.FilePath);
            Assert.True(Project.Saved);
            Assert.True(DocManager.Inst.ChangesSaved);
        }

        /// <summary>A crash or kill partway through a save can only stop it before or after the new project takes
        /// the old one's place: the old project's bytes are never written over.</summary>
        [Fact]
        public void SaveLeavesTheLastSaveWholeUntilTheNewOneIsInPlace() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows can't rename over a file that is open.");
            MakeEdit("first");
            Save(savedPath);
            MakeEdit("second");

            using (var before = new FileStream(savedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                Assert.True(Save(""));

                using var reader = new StreamReader(before);
                Assert.Equal("first", new Yaml().Deserialize<UProject>(reader.ReadToEnd()).name);
            }
            Assert.Equal("second", Format.Ustx.Load(savedPath).name);
            Assert.Equal(new[] { savedPath }, Directory.GetFileSystemEntries(directory));
        }

        [Fact]
        public void ReadOnlyProjectStopsTheSaveAndKeepsItsChanges() {
            MakeEdit("first");
            Save(savedPath);
            MakeEdit("second");
            File.SetAttributes(savedPath, FileAttributes.ReadOnly);
            recorder.Commands.Clear();

            Assert.False(Save(""));

            Assert.Equal("first", Format.Ustx.Load(savedPath).name);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Contains(recorder.Commands, cmd => cmd is ErrorMessageNotification);
            Assert.False(SaveWasPublished);

            File.SetAttributes(savedPath, FileAttributes.Normal);
            Assert.True(Save(""));
            Assert.Equal("second", Format.Ustx.Load(savedPath).name);
        }

        [Fact]
        public void SavingALinkedProjectKeepsTheLink() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link on Windows needs Developer Mode.");
            var target = Path.Combine(directory, "real.ustx");
            File.WriteAllText(target, string.Empty);
            File.CreateSymbolicLink(savedPath, target);
            MakeEdit("linked");

            Assert.True(Save(savedPath));

            Assert.Equal(target, new FileInfo(savedPath).LinkTarget);
            Assert.Equal("linked", Format.Ustx.Load(target).name);
        }

        [Fact]
        public void ASaveAsKeepsUndoAndWritesNoHistoryBesideTheProject() {
            Save(savedPath);
            MakeEdit();
            var moved = Path.Combine(directory, "moved.ustx");

            Assert.True(Save(moved));

            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.Equal(new[] { moved, savedPath }, Directory.GetFileSystemEntries(directory).Order());
            DocManager.Inst.Undo();
            Assert.DoesNotContain("edited", Project.Name);
            Assert.Equal(moved, Project.FilePath);
            Assert.False(DocManager.Inst.ChangesSaved);
        }

        [Fact]
        public void AnAdoptedFileIsTheProjectsWithoutBeingWritten() {
            Save(savedPath);
            MakeEdit();
            var adopted = Path.Combine(directory, "adopted.ustx");
            File.WriteAllText(adopted, "as the host wrote it");

            DocManager.Inst.AdoptFile(adopted);

            Assert.Equal(adopted, Project.FilePath);
            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.True(SaveWasPublished);
            Assert.Equal("as the host wrote it", File.ReadAllText(adopted));
            Assert.True(DocManager.Inst.GetUndoState(out _));
        }

        [Fact]
        public void AFileIsNotAdoptedWhileHistoryWouldStayWithTheLastOne() {
            DocManager.Inst.KeepsHistoryFiles = true;
            Assert.Throws<InvalidOperationException>(() => DocManager.Inst.AdoptFile(savedPath));
        }
    }
}
