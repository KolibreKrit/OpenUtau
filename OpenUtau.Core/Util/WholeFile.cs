using System;
using System.IO;
using System.Text;

namespace OpenUtau.Core.Util {
    /// <summary>
    /// Writes text files so that a crash, a kill or a failed write leaves the file as it was or whole, never cut off.
    /// </summary>
    public static class WholeFile {
        /// <summary>
        /// Writes <paramref name="text"/> to <paramref name="path"/> as UTF-8 with a byte order mark, as
        /// <see cref="File.WriteAllText(string, string?, Encoding)"/> with <see cref="Encoding.UTF8"/> does. The text
        /// goes to a file beside it, named with <paramref name="suffix"/>, which is then renamed over it.
        /// <para>Unless <paramref name="replace"/>, a path that exists is refused. Otherwise a file there is replaced
        /// as writing it in place would: a file that can't be written is refused, a symbolic link stays a link and its
        /// target is written, and the file keeps its permissions. In a folder where no file can be made, a file that
        /// can be written is written in place.</para>
        /// </summary>
        public static void Write(string path, string text, string suffix = ".saving", bool replace = true) {
            string target = path;
            bool exists = false;
            if (replace) {
                if (new FileInfo(path).LinkTarget != null) {
                    target = File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName;
                }
                exists = File.Exists(target);
                if (exists) {
                    // Renaming over a read-only file would replace it, where writing it in place stops.
                    new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
                }
            }
            string partial = target + suffix;
            FileStream stream;
            try {
                stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            } catch (UnauthorizedAccessException) when (exists && !Path.Exists(partial)) {
                File.WriteAllText(target, text, Encoding.UTF8);
                return;
            }
            try {
                using (stream) {
                    using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
                    writer.Write(text);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                if (!exists) {
                    File.Move(partial, target, overwrite: replace);
                    return;
                }
                if (!OperatingSystem.IsWindows()) {
                    File.SetUnixFileMode(partial, File.GetUnixFileMode(target));
                }
                // On Windows this also keeps the file's attributes and access rules; elsewhere it renames.
                File.Replace(partial, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
            } finally {
                File.Delete(partial);
            }
        }
    }
}
