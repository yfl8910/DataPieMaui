using System;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>Explains errors of files, folders and drives in Chinese.</summary>
internal static class FileMessages
{
    private static readonly Regex PathPattern = new(@"['""]((?:[A-Za-z]:|\\)[^'""]*)['""]", RegexOptions.CultureInvariant);
    // OutputFile writes "name.xlsx.<32 digits>.xlsx" or "~<32 digits>.csv" first.
    private static readonly Regex TemporaryPattern = new(@"^(?:~[0-9a-f]{32}\.[^\\]*|(?<name>.+)\.[0-9a-f]{32}(?:\.[^\\.]*)?)$", RegexOptions.CultureInvariant);

    /// <summary>The explanation, or null for other errors.</summary>
    public static string? Chinese(Exception ex)
    {
        if (ex is not (IOException or UnauthorizedAccessException or Win32Exception)) return null;
        // Win32 errors carry the number of Windows itself; the others carry it in the lower half of an 0x8007xxxx result.
        int code = ex is Win32Exception windows ? windows.NativeErrorCode : (ex.HResult & 0xFFFF0000) == 0x80070000 ? ex.HResult & 0xFFFF : 0;
        string? path = Shown((ex as FileNotFoundException)?.FileName ?? (PathPattern.Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : null));
        string named = path == null ? "" : $"“{path}”";
        return code switch
        {
            2 => $"找不到文件{named}。文件可能已被移动、改名或删除。",
            3 => $"找不到文件夹或路径{named}。请检查路径是否正确，磁盘或网络位置是否已连接。",
            5 => $"没有权限访问{named}。它可能是只读的，或所在文件夹不允许写入。请换一个文件夹，或检查权限。",
            32 or 33 => $"文件{named}正在被其他程序使用。请关闭正在使用它的程序，然后重试。",
            39 or 112 => $"磁盘空间不足，无法写入{named}。请清理磁盘，或换一个位置。",
            19 => $"磁盘有写保护，无法写入{named}。",
            15 or 21 => $"磁盘未就绪，无法访问{named}。请确认磁盘已连接。",
            51 or 53 or 55 or 59 or 64 or 67 or 121 or 1231 => $"无法访问网络位置{named}。请检查网络连接和共享文件夹。",
            80 or 183 => $"文件{named}已存在。请换一个名称。",
            123 or 161 => $"文件名或路径{named}的写法不正确。",
            206 => $"路径{named}太长。请缩短文件名，或换一个层级较少的文件夹。",
            1155 => "没有可以打开此类文件的程序。请先安装相应的程序，或打开所在文件夹。",
            _ => null
        };
    }

    /// <summary>The file or folder that the user knows, instead of the temporary file in it.</summary>
    private static string? Shown(string? path)
    {
        if (string.IsNullOrEmpty(path) || TemporaryPattern.Match(Path.GetFileName(path)) is not { Success: true } match) return string.IsNullOrEmpty(path) ? null : path;
        string? folder = Path.GetDirectoryName(path);
        return match.Groups["name"].Success ? Path.Combine(folder ?? "", match.Groups["name"].Value) : folder;
    }
}
