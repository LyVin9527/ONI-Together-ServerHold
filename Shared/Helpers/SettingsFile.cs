#nullable enable
using System;
using System.Globalization;
using System.IO;

namespace Shared.Helpers
{
    public enum SettingsFileState : byte
    {
        /// <summary>There is no file: the defaults, which may be written.</summary>
        Missing = 0,
        Loaded = 1,
        /// <summary>There is a file, but it is empty, cut off or has a mistake in it. It has to be kept before anything is written.</summary>
        Damaged = 2,
        /// <summary>There is a file, but another program holds it. Writing the defaults now would lose it.</summary>
        Unreadable = 3,
    }

    /// <summary>
    /// Reads a settings file and tells apart what the options library calls "no settings" alike: a file that was only in use for
    /// a moment was overwritten with the defaults that way, and so was one with a single wrong comma.
    /// </summary>
    public static class SettingsFile
    {
        /// <summary>Another program (cloud sync, virus scanner, a second game) is usually done after a few moments.</summary>
        public const int Attempts = 5;

        /// <param name="readText">Reads the whole file; throws like File.ReadAllText.</param>
        /// <param name="parse">Throws, or returns null, when the text is no settings object.</param>
        /// <param name="problem">What is wrong, with line and position when the parser knows them; empty otherwise.</param>
        /// <param name="wait">Called between two attempts.</param>
        public static SettingsFileState Read<T>(Func<string> readText, Func<string, T?> parse, out T? value, out string problem, System.Action? wait = null) where T : class
        {
            value = null;
            problem = string.Empty;
            for (int attempt = 1; ; attempt++)
            {
                SettingsFileState state;
                try
                {
                    string text = readText();
                    value = string.IsNullOrWhiteSpace(text) ? null : parse(text);
                    if (value != null)
                    {
                        problem = string.Empty;
                        return SettingsFileState.Loaded;
                    }
                    problem = "the file is empty";
                    state = SettingsFileState.Damaged;
                }
                catch (FileNotFoundException)
                {
                    return SettingsFileState.Missing;
                }
                catch (DirectoryNotFoundException)
                {
                    return SettingsFileState.Missing;
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                    state = ex is IOException || ex is UnauthorizedAccessException ? SettingsFileState.Unreadable : SettingsFileState.Damaged;
                }
                if (attempt == Attempts)
                    return state;
                wait?.Invoke();
            }
        }

        /// <summary>Renames a file that cannot be used, so that nothing overwrites it. Returns its new path; empty when it is gone.</summary>
        public static string SetAside(string path, System.DateTime now)
        {
            if (!File.Exists(path))
                return string.Empty;
            string kept = path + ".bad-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            for (int n = 2; File.Exists(kept); n++)
                kept = path + ".bad-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + n.ToString(CultureInfo.InvariantCulture);
            File.Move(path, kept);
            return kept;
        }
    }
}
