using System.IO;

namespace WBDropp.Models;

internal sealed record FinalFolderProgress(string Folder, int Total)
{
    public string Name => Path.GetFileName(Folder) is { Length: > 0 } name ? name : Folder;
    public int Correct { get; init; }
    public int Replaced { get; init; }
    public int Failed { get; init; }
    public int Done => Correct + Replaced + Failed;
    public string Status { get; init; } = "В очереди";
    public string? CurrentFile { get; init; }
    public string Detail => $"{Correct} по размеру   ·   заменено {Replaced}   ·   ошибок {Failed}";
    public string Count => $"{Done} / {Total}";
}
