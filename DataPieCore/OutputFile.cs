using System;
using System.IO;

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
