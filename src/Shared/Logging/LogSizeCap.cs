namespace FeeSyncer.Shared.Logging;

/// <summary>
/// Keeps the log folder under a total size by deleting the oldest files first.
/// Serilog only limits rolled files by age, so a very chatty service could otherwise fill the disk.
/// </summary>
public static class LogSizeCap
{
    /// <summary>Deletes old <c>*.json</c> log files until the folder fits in <paramref name="maxBytes"/>. Returns how many were deleted.</summary>
    /// <remarks>The newest file of each application is never deleted, because it is the one being written.</remarks>
    public static int Enforce(string directory, long maxBytes)
    {
        if (maxBytes <= 0 || !Directory.Exists(directory))
        {
            return 0;
        }

        FileInfo[] files;
        try
        {
            files = new DirectoryInfo(directory).GetFiles("*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        var total = files.Sum(f => f.Length);
        if (total <= maxBytes)
        {
            return 0;
        }

        var newestPerApplication = files
            .GroupBy(ApplicationName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).First().FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var deleted = 0;
        foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            if (total <= maxBytes)
            {
                break;
            }

            if (newestPerApplication.Contains(file.FullName))
            {
                continue;
            }

            try
            {
                var length = file.Length;
                file.Delete();
                total -= length;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked by another process; the next pass will try again.
            }
        }

        return deleted;
    }

    // Files are named "{application}-{date}.json" or "{application}-{date}_001.json".
    private static string ApplicationName(FileInfo file)
    {
        var name = Path.GetFileNameWithoutExtension(file.Name);
        var dash = name.LastIndexOf('-');
        return dash > 0 ? name[..dash] : name;
    }
}
