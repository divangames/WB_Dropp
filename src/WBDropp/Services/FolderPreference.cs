namespace WBDropp.Services;

public sealed class FolderPreference(string filePath, string? defaultFolder = null)
{
    public string? Load(bool requireExistingFolder = true)
    {
        try
        {
            if (!File.Exists(filePath)) return defaultFolder;
            var saved = File.ReadAllText(filePath);
            if (Path.IsPathFullyQualified(saved) && (!requireExistingFolder || Directory.Exists(saved))) return saved;
            File.Delete(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.Error("Не удалось прочитать настройку папки.", ex);
        }
        return defaultFolder;
    }

    public bool Save(string folder)
    {
        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            if (string.Equals(folder, defaultFolder, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(filePath);
                return true;
            }
            File.WriteAllText(temp, folder);
            File.Move(temp, filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Error("Не удалось сохранить настройку папки.", ex);
            return false;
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
