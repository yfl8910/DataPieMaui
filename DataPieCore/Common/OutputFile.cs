using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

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
        public static void WriteAll(IReadOnlyList<string> paths, Action<string[]> write, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var temporary = paths.Select(path => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "~" + Guid.NewGuid().ToString("N") + Path.GetExtension(path))).ToArray();
            try
            {
                write(temporary);
                // Once publishing starts, finish moving the files even if cancellation arrives.
                cancellation.ThrowIfCancellationRequested();
                for (int i = 0; i < temporary.Length; i++) File.Move(temporary[i], paths[i], overwrite: true);
            }
            finally { foreach (string path in temporary) Discard(path); }
        }

        private static void Discard(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
