using System;
using System.IO;
using System.Text;
using Xunit;

namespace OpenUtau.Core.Util {
    public class WholeFileTest : IDisposable {
        readonly string directory;
        readonly string path;

        public WholeFileTest() {
            directory = Path.Combine(Path.GetTempPath(), "OpenUtauWholeFileTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            path = Path.Combine(directory, "song.ustx");
        }

        public void Dispose() {
            try {
                if (!OperatingSystem.IsWindows()) {
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                foreach (var file in Directory.GetFiles(directory)) {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(directory, recursive: true);
            } catch (Exception) {
                // A leftover temp directory is not worth failing a test over.
            }
        }

        static byte[] Utf8(string text) {
            var preamble = Encoding.UTF8.GetPreamble();
            var body = Encoding.UTF8.GetBytes(text);
            var bytes = new byte[preamble.Length + body.Length];
            preamble.CopyTo(bytes, 0);
            body.CopyTo(bytes, preamble.Length);
            return bytes;
        }

        string[] Files() => Directory.GetFileSystemEntries(directory);

        [Fact]
        public void WritesUtf8WithAByteOrderMarkAsFileWriteAllTextDoes() {
            WholeFile.Write(path, "name: ソング\n");

            Assert.Equal(Utf8("name: ソング\n"), File.ReadAllBytes(path));
            Assert.Equal(new[] { path }, Files());
        }

        /// <summary>A kill partway through can only stop it before or after the rename: the old file's bytes are
        /// never written over, so a reader that opened it before the write still reads all of it.</summary>
        [Fact]
        public void ReplacingNeverWritesOverTheOldFile() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows can't rename over a file that is open.");
            File.WriteAllText(path, "old project", Encoding.UTF8);

            using (var before = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                WholeFile.Write(path, "new project, longer than the old one");

                using var reader = new StreamReader(before, Encoding.UTF8);
                Assert.Equal("old project", reader.ReadToEnd());
            }
            Assert.Equal(Utf8("new project, longer than the old one"), File.ReadAllBytes(path));
            Assert.Equal(new[] { path }, Files());
        }

        [Fact]
        public void AWriteThatFailsLeavesTheOldFile() {
            File.WriteAllText(path, "old project", Encoding.UTF8);
            // A folder where the new file would go stops the write, as a full disk would.
            Directory.CreateDirectory(path + ".saving");

            Assert.ThrowsAny<Exception>(() => WholeFile.Write(path, "new project"));

            Assert.Equal("old project", File.ReadAllText(path, Encoding.UTF8));
        }

        [Fact]
        public void AReadOnlyFileIsRefusedAndKept() {
            File.WriteAllText(path, "old project", Encoding.UTF8);
            File.SetAttributes(path, FileAttributes.ReadOnly);

            Assert.Throws<UnauthorizedAccessException>(() => WholeFile.Write(path, "new project"));

            Assert.Equal("old project", File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal(new[] { path }, Files());

            File.SetAttributes(path, FileAttributes.Normal);
            WholeFile.Write(path, "new project");
            Assert.Equal("new project", File.ReadAllText(path, Encoding.UTF8));
        }

        [Fact]
        public void ALinkStaysALinkToTheFileItWrites() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link on Windows needs Developer Mode.");
            var target = Path.Combine(directory, "elsewhere", "real.ustx");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "old project", Encoding.UTF8);
            File.CreateSymbolicLink(path, Path.Combine("elsewhere", "real.ustx"));

            WholeFile.Write(path, "new project");

            Assert.Equal(Path.Combine("elsewhere", "real.ustx"), new FileInfo(path).LinkTarget);
            Assert.Equal("new project", File.ReadAllText(target, Encoding.UTF8));
            Assert.Equal(new[] { target }, Directory.GetFileSystemEntries(Path.GetDirectoryName(target)!));
        }

        [Fact]
        public void TheFileKeepsItsPermissions() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no Unix file modes.");
            File.WriteAllText(path, "old project", Encoding.UTF8);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(path, mode);

            WholeFile.Write(path, "new project");

            Assert.Equal(mode, File.GetUnixFileMode(path));
        }

        [Fact]
        public void AWritableFileInAFolderThatIsNotIsWrittenInPlace() {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no Unix file modes.");
            File.WriteAllText(path, "old project", Encoding.UTF8);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            WholeFile.Write(path, "new project");

            Assert.Equal("new project", File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal(new[] { path }, Files());
        }

        [Fact]
        public void WithoutReplaceAFileThereIsRefusedAndKept() {
            WholeFile.Write(path, "first", replace: false);
            Assert.Equal("first", File.ReadAllText(path, Encoding.UTF8));

            Assert.ThrowsAny<IOException>(() => WholeFile.Write(path, "second", replace: false));

            Assert.Equal("first", File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal(new[] { path }, Files());
        }
    }
}
