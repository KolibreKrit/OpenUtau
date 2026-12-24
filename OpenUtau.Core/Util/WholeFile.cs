using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenUtau.Core.Util {
    /// <summary>
    /// Writes files so that a crash, a kill or a failed write leaves the file as it was or whole, never cut off.
    /// </summary>
    public static class WholeFile {
        /// <summary>
        /// Writes <paramref name="text"/> to <paramref name="path"/> as UTF-8, as
        /// <see cref="Write(string, byte[], string, bool)"/> does.
        /// </summary>
        public static void Write(string path, string text, string suffix = ".saving", bool replace = true) {
            Write(path, new UTF8Encoding(false).GetBytes(text), suffix, replace);
        }

        /// <summary>
        /// Writes <paramref name="bytes"/> to <paramref name="path"/>. They go to a new file beside it, named with <paramref name="suffix"/> in place of anything left there, which
        /// is then renamed over it. A folder where no file can be made refuses the write.
        /// <para>Unless <paramref name="replace"/>, a path that exists is refused. Otherwise a file there is replaced
        /// as writing it in place would: a file that can't be written is refused, a symbolic link stays a link and
        /// the file it opens is written, and on macOS and Linux the file keeps its permissions. Other metadata, such
        /// as access control lists, comes from the new file.</para>
        /// </summary>
        public static void Write(string path, byte[] bytes, string suffix = ".saving", bool replace = true) {
            string target = replace ? Opened(path) : path;
            bool exists = replace && File.Exists(target);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (exists) {
                // Renaming over a read-only file would replace it, where writing it in place stops.
                new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
                if (!OperatingSystem.IsWindows()) {
                    // Created no more open than the file, so a private project's text is never readable by others.
                    options.UnixCreateMode = File.GetUnixFileMode(target);
                }
            }
            string partial = target + suffix;
            File.Delete(partial);
            try {
                using (var stream = new FileStream(partial, options)) {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                if (options.UnixCreateMode is UnixFileMode mode && !OperatingSystem.IsWindows()) {
                    // The process's umask narrowed the mode it was created with.
                    File.SetUnixFileMode(partial, mode);
                }
                // One rename, which leaves either file at the path. File.Replace can fail after removing the old one.
                File.Move(partial, target, overwrite: replace);
            } finally {
                File.Delete(partial);
            }
        }

        /// <summary>The file opening <paramref name="path"/> reaches: the path itself unless it is a symbolic link.
        /// A dangling link gives the file it names, which writing through it would create.</summary>
        static string Opened(string path) {
            if (new FileInfo(path).LinkTarget == null) {
                return path;
            }
            // .NET reads a link's ".." from the name, but macOS and Linux read it after following linked folders.
            if (!OperatingSystem.IsWindows()) {
                var resolved = realpath(path, IntPtr.Zero);
                if (resolved != IntPtr.Zero) {
                    try {
                        return Marshal.PtrToStringUTF8(resolved)!;
                    } finally {
                        free(resolved);
                    }
                }
            }
            return File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName;
        }

        [DllImport("libc", SetLastError = true)]
        static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

        [DllImport("libc")]
        static extern void free(IntPtr pointer);
    }
}
