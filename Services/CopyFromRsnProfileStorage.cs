using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SP_CopyFromRSN.Models;

namespace SP_CopyFromRSN.Services
{
    /// <summary>Хранение JSON-профилей переноса.</summary>
    public static class CopyFromRsnProfileStorage
    {
        private const string ConfigFolderName = "SP_CopyFromRSN";
        private const string ConfigsSubfolder = "Configs";
        private const string ActiveProfileFileName = "active-profile.txt";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static string GetConfigRoot(string revitVersion) =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Autodesk", "Revit", "Addins", revitVersion, ConfigFolderName);

        public static string GetConfigsFolder(string revitVersion) =>
            Path.Combine(GetConfigRoot(revitVersion), ConfigsSubfolder);

        public static string GetProfileFilePath(string revitVersion, string profileName) =>
            Path.Combine(GetConfigsFolder(revitVersion), SanitizeFileName(profileName) + ".json");

        public static string GetStateFilePath(CopyFromRsnProfile profile) =>
            Path.Combine(
                string.IsNullOrWhiteSpace(profile.LocalDownloadFolder) ? @"C:\Temp\" : profile.LocalDownloadFolder.Trim(),
                "RSNCopyMacro.state");

        public static void EnsureFolders(string revitVersion)
        {
            Directory.CreateDirectory(GetConfigsFolder(revitVersion));
        }

        public static CopyFromRsnProfile CreateDefaultProfile(string revitVersion)
        {
            var profile = new CopyFromRsnProfile
            {
                Name = "По умолчанию",
                RevitServerToolPath = GetDefaultRevitServerToolPath(revitVersion)
            };
            return Normalize(profile);
        }

        public static string GetDefaultRevitServerToolPath(string revitVersion)
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string toolPath = Path.Combine(
                programFiles,
                "Autodesk",
                "Revit " + revitVersion,
                "RevitServerToolCommand",
                "RevitServerTool.exe");

            if (File.Exists(toolPath))
                return toolPath;

            // Запасной путь из макроса
            return Path.Combine(
                @"X:\Autodesk\Revit\" + revitVersion,
                "Revit " + revitVersion,
                "RevitServerToolCommand",
                "RevitServerTool.exe");
        }

        public sealed class ProfileFileEntry
        {
            public ProfileFileEntry(string name, string filePath)
            {
                Name = name;
                FilePath = filePath;
            }

            public string Name { get; }
            public string FilePath { get; }
        }

        public static List<ProfileFileEntry> ListProfileFiles(string revitVersion)
        {
            EnsureFolders(revitVersion);
            return Directory.GetFiles(GetConfigsFolder(revitVersion), "*.json")
                .Select(path => new ProfileFileEntry(
                    Path.GetFileNameWithoutExtension(path) ?? string.Empty,
                    path))
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static List<string> ListProfileNames(string revitVersion) =>
            ListProfileFiles(revitVersion).Select(entry => entry.Name).ToList();

        public static bool TryLoadProfileFromFile(
            string filePath,
            string revitVersion,
            out CopyFromRsnProfile? profile,
            out string? error)
        {
            profile = null;
            error = null;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                error = "Файл профиля не найден: " + filePath;
                CopyFromRsnLogger.Warning("Profiles", error);
                return false;
            }

            try
            {
                string json = ReadAllTextShared(filePath);
                var loaded = JsonSerializer.Deserialize<CopyFromRsnProfile>(json, JsonOptions);
                if (loaded == null)
                {
                    error = "Файл профиля пуст или не распознан (null): " + Path.GetFileName(filePath);
                    CopyFromRsnLogger.Warning("Profiles", error);
                    return false;
                }

                string fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(fileNameWithoutExt))
                    loaded.Name = fileNameWithoutExt;

                // Старые профили без поля — по умолчанию включено
                if (json.IndexOf("suppressOpenWarnings", StringComparison.OrdinalIgnoreCase) < 0)
                    loaded.SuppressOpenWarnings = true;

                // Старые профили без этих флагов считаем RSN-профилями для сохранения прежнего поведения
                if (json.IndexOf("useSourceRevitServer", StringComparison.OrdinalIgnoreCase) < 0)
                    loaded.UseSourceRevitServer = true;
                if (json.IndexOf("useTargetRevitServer", StringComparison.OrdinalIgnoreCase) < 0)
                    loaded.UseTargetRevitServer = true;

                profile = Normalize(loaded);
                return true;
            }
            catch (Exception ex)
            {
                error = "Не удалось прочитать профиль «" + Path.GetFileName(filePath) + "»: " + ex.Message;
                CopyFromRsnLogger.Error("Profiles", error, ex);
                return false;
            }
        }

        public static CopyFromRsnProfile LoadProfile(string revitVersion, string profileName)
        {
            string? path = ResolveExistingProfileFilePath(revitVersion, profileName);
            if (path == null)
                return CreateDefaultProfile(revitVersion);

            if (TryLoadProfileFromFile(path, revitVersion, out CopyFromRsnProfile? loaded, out _) &&
                loaded != null)
            {
                loaded.Name = profileName;
                return loaded;
            }

            return CreateDefaultProfile(revitVersion);
        }

        private static string? ResolveExistingProfileFilePath(string revitVersion, string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName))
                return null;

            string directPath = GetProfileFilePath(revitVersion, profileName);
            if (File.Exists(directPath))
                return directPath;

            // Файл на диске мог иметь пробел в конце имени до .json — SanitizeFileName его обрезает.
            string folder = GetConfigsFolder(revitVersion);
            string rawPath = Path.Combine(folder, profileName + ".json");
            if (File.Exists(rawPath))
                return rawPath;

            if (Directory.Exists(folder))
            {
                string trimmed = profileName.Trim();
                foreach (string file in Directory.GetFiles(folder, "*.json"))
                {
                    string fileName = Path.GetFileNameWithoutExtension(file) ?? string.Empty;
                    if (string.Equals(fileName, profileName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fileName.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
            }

            return null;
        }

        private static string ReadAllTextShared(string path)
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        public static CopyFromRsnProfile LoadActiveProfile(string revitVersion)
        {
            EnsureFolders(revitVersion);
            string activePath = Path.Combine(GetConfigRoot(revitVersion), ActiveProfileFileName);
            string activeName = File.Exists(activePath)
                ? File.ReadAllText(activePath).Trim()
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(activeName) && ListProfileNames(revitVersion).Contains(activeName))
                return LoadProfile(revitVersion, activeName);

            var names = ListProfileNames(revitVersion);
            if (names.Count > 0)
                return LoadProfile(revitVersion, names[0]);

            var defaultProfile = CreateDefaultProfile(revitVersion);
            SaveProfile(revitVersion, defaultProfile);
            SetActiveProfile(revitVersion, defaultProfile.Name);
            return defaultProfile;
        }

        public static void SaveProfile(string revitVersion, CopyFromRsnProfile profile)
        {
            EnsureFolders(revitVersion);
            var normalized = Normalize(profile);
            string path = GetProfileFilePath(revitVersion, normalized.Name);
            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            File.WriteAllText(path, json);
        }

        public static void DeleteProfile(string revitVersion, string profileName)
        {
            string path = GetProfileFilePath(revitVersion, profileName);
            if (File.Exists(path))
                File.Delete(path);
        }

        public static void SetActiveProfile(string revitVersion, string profileName)
        {
            EnsureFolders(revitVersion);
            string activePath = Path.Combine(GetConfigRoot(revitVersion), ActiveProfileFileName);
            File.WriteAllText(activePath, profileName);
        }

        public static CopyFromRsnProfile Normalize(CopyFromRsnProfile profile)
        {
            profile.RunTimes = profile.RunTimes?
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct()
                .ToList() ?? new List<string>();

            if (profile.RunTimes.Count == 0)
                profile.RunTimes.Add("08:00");

            profile.WeekDays = profile.WeekDays?.Distinct().ToList() ?? new List<int>();
            if (profile.WeekDays.Count == 0)
                profile.WeekDays.AddRange(new[] { 1, 2, 3, 4, 5 });

            profile.Models = profile.Models ?? new List<ModelCopyEntryData>();
            profile.Links = profile.Links ?? new List<LinkCopyEntryData>();

            if (string.IsNullOrWhiteSpace(profile.LocalDownloadFolder))
                profile.LocalDownloadFolder = @"C:\Temp\";

            if (!profile.LocalDownloadFolder.EndsWith("\\", StringComparison.Ordinal))
                profile.LocalDownloadFolder += "\\";

            // TargetServer намеренно не подставляем из SourceServer:
            // пустой целевой сервер должен оставаться пустым (RSN→файл или валидация).

            return profile;
        }

        public static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }
    }
}
