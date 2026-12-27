namespace DataPieMaui.Services.Shared;

/// <summary>Looks for files and folders without blocking the window: a network location that does not answer takes about 20 seconds.</summary>
internal sealed class PathCheck(Action answered)
{
    private const int QuickMilliseconds = 50, RepeatMilliseconds = 10000;
    private (bool Folder, string Path) wanted, known;
    private bool exists, looking, slow;
    private long time;

    /// <summary>Whether the answer for the last path is still missing.</summary>
    public bool Pending => wanted != known;

    /// <summary>Returns false until the answer is known. Slow answers are reported later and kept for a while.</summary>
    public bool Exists(bool folder, string path)
    {
        wanted = (folder, path);
        if (string.IsNullOrWhiteSpace(path)) { known = wanted; exists = false; return false; }
        if (!looking && !(slow && known == wanted && Environment.TickCount64 - time < RepeatMilliseconds)) Look(wanted);
        return known == wanted && exists;
    }

    private async void Look((bool Folder, string Path) asked)
    {
        looking = true;
        var look = RunAsync(() => asked.Folder ? Directory.Exists(asked.Path) : File.Exists(asked.Path));
        bool late = !look.IsCompleted, found = await look;
        (known, exists, slow, looking, time) = (asked, found, late, false, Environment.TickCount64);
        if (late) answered();
    }

    /// <summary>Runs in the background. A quick answer is there on return, so that the page does not flicker.</summary>
    public static Task<T> RunAsync<T>(Func<T> look)
    {
        var task = Task.Run(look);
        Task.WaitAny([task], QuickMilliseconds);
        return task;
    }
}
