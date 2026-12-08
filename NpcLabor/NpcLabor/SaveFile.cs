using System;
using System.IO;
using Newtonsoft.Json;

namespace NpcLabor;

/// <summary>
/// Crash-safe json state files.
///
/// Every slice wrote its state with a bare <c>File.WriteAllText</c> straight onto the live
/// file. A write interrupted mid-file leaves truncated json; the next Load clears the
/// mission list and returns, while the workers still carry their dispatched flags and a
/// party slot - the player loses the squad with nothing to restore from.
///
/// Writes here go to a sibling <c>.tmp</c> and are swapped in with <c>File.Replace</c>,
/// which keeps the previous version as <c>.bak</c>. Reads fall back to that backup when
/// the primary file is missing, empty, or no longer parses.
/// </summary>
internal static class SaveFile
{
    internal static bool Write(string path, string json)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        string tmp = path + ".tmp";
        string bak = path + ".bak";

        try
        {
            File.WriteAllText(tmp, json);

            if (File.Exists(path))
            {
                // Atomic on the same volume: tmp becomes path, the old file becomes bak.
                File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmp, path);
            }

            return true;
        }
        catch (Exception ex)
        {
            Plugin.LogWarn("state write failed (" + Path.GetFileName(path) + "): " + ex.Message);
            TryDelete(tmp);
            return false;
        }
    }

    /// <summary>
    /// Parse a state file, falling back to the <c>.bak</c> written by <see cref="Write"/>.
    /// Returns null when the file does not exist (fresh save) or when both copies are bad.
    /// </summary>
    internal static T? TryLoad<T>(string path) where T : class
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        T? primary = TryParse<T>(path, out bool corrupt);
        if (primary != null)
        {
            return primary;
        }

        if (!corrupt)
        {
            // No file at all - a fresh save, not a recovery.
            return null;
        }

        T? backup = TryParse<T>(path + ".bak", out _);
        if (backup != null)
        {
            Plugin.LogWarn("state file unreadable, recovered from backup: " + Path.GetFileName(path));
        }

        return backup;
    }

    static T? TryParse<T>(string path, out bool corrupt) where T : class
    {
        corrupt = false;

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                corrupt = true;
                return null;
            }

            T? value = JsonConvert.DeserializeObject<T>(json);
            if (value == null)
            {
                corrupt = true;
            }

            return value;
        }
        catch (Exception ex)
        {
            corrupt = true;
            Plugin.LogWarn("state parse failed (" + Path.GetFileName(path) + "): " + ex.Message);
            return null;
        }
    }

    static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
