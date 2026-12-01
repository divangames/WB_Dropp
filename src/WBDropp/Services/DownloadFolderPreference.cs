namespace WBDropp.Services;

internal sealed class DownloadFolderPreference(string filePath)
{
    internal static string DefaultFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "WB Dropp");

    public string Load()
    {
        try
        {
            if (!File.Exists(filePath)) return DefaultFolder;
            var saved = File.ReadAllText(filePath);
            if (Path.IsPathFullyQualified(saved) && Directory.Exists(saved)) return saved;
            File.Delete(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.Error("Не удалось прочитать папку загрузки.", ex);
        }
        return DefaultFolder;
    }

    public void Save(string folder)
    {
        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            if (string.Equals(folder, DefaultFolder, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(filePath);
                return;
            }
            File.WriteAllText(temp, folder);
            File.Move(temp, filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Error("Не удалось сохранить папку загрузки.", ex);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Error("Не удалось удалить временный файл настройки.", ex);
            }
        }
    }
}
