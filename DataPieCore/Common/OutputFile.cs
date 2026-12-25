using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DataPieCore
{
    /// <summary>Publishes a finished file in one step, so that a failed export keeps the previous one.</summary>
    internal static class OutputFile
    {
        public static void Write(string path, Action<string> write)
        {
            path = Path.GetFullPath(path);
            // Some writers choose the format by the extension.
            string temporary = path + "." + Guid.NewGuid().ToString("N") + Path.GetExtension(path);
            try
            {
                write(temporary);
                File.Move(temporary, path, overwrite: true);
            }
            finally { Discard(temporary); }
        }

        /// <summary>Writes several files of one folder and replaces existing ones only after all have been written.</summary>
        public static void WriteAll(IReadOnlyList<string> paths, Action<string[]> write)
        {
            var temporary = paths.Select(path => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "~" + Guid.NewGuid().ToString("N") + Path.GetExtension(path))).ToArray();
            try
            {
                write(temporary);
                for (int i = 0; i < temporary.Length; i++) File.Move(temporary[i], paths[i], overwrite: true);
            }
            finally { foreach (string path in temporary) Discard(path); }
        }

        /// <summary>The save dialog creates an empty file. Without this, a failed or refused operation would leave it behind.</summary>
        public static void DiscardEmpty(string path)
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length == 0) Discard(path);
        }

        private static void Discard(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
