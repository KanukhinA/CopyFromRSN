using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using SP_CopyFromRSN.Models;

namespace SP_CopyFromRSN.Services
{
    /// <summary>Основная логика копирования моделей с RSN (из макроса).</summary>
    public sealed class CopyFromRsnService
    {
        private readonly Application _application;
        private readonly CopyFromRsnProfile _profile;
        private readonly Action<string, bool> _log;

        public CopyFromRsnService(Application application, CopyFromRsnProfile profile, Action<string, bool> log)
        {
            _application = application;
            _profile = CopyFromRsnProfileStorage.Normalize(profile.Clone());
            _log = log;
        }

        public string Execute()
        {
            Directory.CreateDirectory(_profile.LocalDownloadFolder);
            DeleteOldLogs();
            ValidateSettings();

            List<ModelCopyRow> models = BuildModelRows();
            RunPreflightChecks(models);

            List<string> skippedModels;
            List<string> consoleErrors;
            Dictionary<string, string> localPaths =
                PrepareLocalModelCopies(models, out skippedModels, out consoleErrors);

            if (_profile.RepathLinks)
                RepathExternalLinks(localPaths, BuildLinkRows());
            else
                Log("Замена путей связанных файлов отключена.");

            int savedCount = 0;
            int failedCount = skippedModels.Count;

            foreach (ModelCopyRow model in models)
            {
                // Модели, которые не удалось подготовить (например, нет файла на RSN),
                // пропускаем: ошибка уже записана в журнал, процесс не останавливаем.
                if (!localPaths.TryGetValue(model.ModelName, out string? localPath))
                    continue;

                try
                {
                    OpenDetachAndSave(localPath, ResolveTargetPath(model.TargetPath), true);
                    savedCount++;
                }
                catch (Exception auditException)
                {
                    Log(
                        "Не удалось обработать " + model.ModelName +
                        " с Audit=true: " + auditException.Message +
                        ". Повторяем без аудита.",
                        true);

                    try
                    {
                        OpenDetachAndSave(localPath, ResolveTargetPath(model.TargetPath), false);
                        savedCount++;
                    }
                    catch (Exception exception)
                    {
                        failedCount++;
                        string error =
                            "Ошибка обработки " + model.ModelName + ": " + exception.Message;
                        Log("Ошибка обработки " + model.ModelName + ": " + exception, true);
                        consoleErrors.Add(error);
                    }
                }
            }

            string result =
                "Обработка завершена. Сохранено: " + savedCount +
                ", ошибок: " + failedCount + ".";
            if (consoleErrors.Count > 0)
            {
                result += Environment.NewLine + Environment.NewLine + "Ошибки:" +
                          Environment.NewLine + string.Join(Environment.NewLine, consoleErrors);
            }

            Log(result.Replace(Environment.NewLine, " | "));

            // О пропущенных моделях сообщаем отдельным диалогом, не прерывая процесс.
            if (skippedModels.Count > 0)
            {
                Autodesk.Revit.UI.TaskDialog.Show(
                    "SP CopyFromRSN",
                    "Эти модели не найдены по указанным путям и пропущены " +
                    "(подробности в консоли и журнале):\n\n" + string.Join("\n", skippedModels));
            }

            return result;
        }

        public static void ValidateProfile(CopyFromRsnProfile profile)
        {
            var normalized = CopyFromRsnProfileStorage.Normalize(profile.Clone());

            if (string.IsNullOrWhiteSpace(normalized.LocalDownloadFolder))
                throw new InvalidOperationException("Укажите папку загрузки на вкладке «Общие».");

            bool hasRsnSources = normalized.Models.Any(m => UsesRsnPath(m.SourcePath));
            bool hasRelativeRsnSources = normalized.Models.Any(m => UsesRelativeRsnPath(m.SourcePath));
            bool hasRelativeRsnTargets = normalized.Models.Any(m => UsesRelativeRsnPath(m.TargetPath));

            if (hasRelativeRsnSources && !normalized.UseSourceRevitServer)
                throw new InvalidOperationException(
                    "Для относительных исходных путей на RSN включите флаг «Revit Server» или задайте полный путь RSN/файловый путь.");

            if (hasRelativeRsnSources && string.IsNullOrWhiteSpace(normalized.SourceServer))
                throw new InvalidOperationException(
                    "Укажите исходный сервер RSN на вкладке «Модели» или задайте полный путь RSN/файловый путь.");

            if (hasRelativeRsnTargets && !normalized.UseTargetRevitServer)
                throw new InvalidOperationException(
                    "Для относительных целевых путей на RSN включите флаг «Revit Server» или задайте полный путь RSN/файловый путь.");

            if (hasRelativeRsnTargets && string.IsNullOrWhiteSpace(normalized.TargetServer))
                throw new InvalidOperationException(
                    "Укажите целевой сервер RSN на вкладке «Модели» или задайте полный путь RSN/файловый путь.");

            if (hasRsnSources && string.IsNullOrWhiteSpace(normalized.RevitServerToolPath))
                throw new InvalidOperationException(
                    "Укажите путь к RevitServerTool.exe на вкладке «Общие» для загрузки моделей из RSN.");

            if (hasRsnSources && !File.Exists(normalized.RevitServerToolPath))
                throw new InvalidOperationException(
                    "Не найден RevitServerTool.exe:\n" + normalized.RevitServerToolPath);

            if (normalized.Models.Count == 0)
                throw new InvalidOperationException(
                    "Добавьте хотя бы одну модель на вкладке «Модели».");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < normalized.Models.Count; i++)
            {
                ModelCopyEntryData model = normalized.Models[i];
                int row = i + 1;

                if (string.IsNullOrWhiteSpace(model.SourcePath))
                    throw new InvalidOperationException(
                        "Строка " + row + ": не заполнен исходный путь к модели.");

                if (string.IsNullOrWhiteSpace(model.TargetPath))
                    throw new InvalidOperationException(
                        "Строка " + row + ": не заполнен целевой путь к модели.");

                string modelName;
                try
                {
                    modelName = GetModelName(model.SourcePath);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Строка " + row + ": " + ex.Message, ex);
                }

                if (!names.Add(modelName))
                    throw new InvalidOperationException(
                        "Строка " + row + ": модель с именем «" + modelName +
                        "» уже есть в списке (имена файлов должны быть уникальны).");
            }
        }

        private void ValidateSettings()
        {
            ValidateProfile(_profile);

            if (_profile.RepathLinks && _profile.Links.Count == 0)
                Log("Включена замена связей, но список связей пуст.", true);
        }

        private List<ModelCopyRow> BuildModelRows()
        {
            return _profile.Models
                .Select(m => CreateModelRow(m.SourcePath, m.TargetPath))
                .ToList();
        }

        private List<LinkCopyRow> BuildLinkRows()
        {
            return _profile.Links
                .Select(l => new LinkCopyRow(l.ModelName, l.OldPath, l.NewPath))
                .ToList();
        }

        /// <summary>
        /// Подготавливает локальные копии моделей для дальнейшей обработки:
        /// из RSN через RevitServerTool или прямым копированием из файловой системы.
        /// Модель, которую не удалось подготовить, пропускается с записью в журнал
        /// и добавлением в <paramref name="skippedModels"/> — процесс не останавливается.
        /// </summary>
        private Dictionary<string, string> PrepareLocalModelCopies(
            List<ModelCopyRow> models,
            out List<string> skippedModels,
            out List<string> consoleErrors)
        {
            var localPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            skippedModels = new List<string>();
            consoleErrors = new List<string>();
            Directory.CreateDirectory(_profile.LocalDownloadFolder);

            // Как в Dynamo: -d — папка со слэшем «/» (не полный путь к .rvt)
            string destinationFolder = NormalizeDownloadFolderForTool(_profile.LocalDownloadFolder);

            foreach (ModelCopyRow model in models)
            {
                string localPath = Path.Combine(_profile.LocalDownloadFolder, model.ModelName);
                if (localPaths.ContainsKey(model.ModelName))
                    throw new InvalidDataException(
                        "Обнаружены модели с одинаковым именем: " + model.ModelName);

                try
                {
                    if (File.Exists(localPath))
                        File.Delete(localPath);

                    if (model.IsFileSystemSource)
                    {
                        Log("Копирование локальной копии " + model.ModelName + " из файловой структуры.");
                        CopyModelFromFileSystem(model.ResolvedSourcePath, localPath);
                    }
                    else
                    {
                        Log("Загрузка локальной копии " + model.ModelName + " из RSN.");
                        try
                        {
                            RunRevitServerTool(
                                model.ResolvedSourcePath, model.SourceServer, destinationFolder);
                        }
                        catch (Exception downloadException)
                        {
                            throw WrapStageException(
                                "загрузка из RSN", model.ModelName, downloadException);
                        }
                    }

                    ValidateLocalModelCopy(localPath, model.ModelName);
                    localPaths.Add(model.ModelName, localPath);
                }
                catch (Exception exception)
                {
                    // Удаляем возможный недокачанный файл, чтобы не открыть его как модель.
                    try
                    {
                        if (File.Exists(localPath))
                            File.Delete(localPath);
                    }
                    catch
                    {
                        // Ошибка удаления временного файла не критична
                    }

                    string error =
                        "Модель " + model.ModelName + " пропущена: " + exception.Message;
                    Log(error, true);
                    consoleErrors.Add(error);
                    skippedModels.Add(model.ModelName + " (" + model.SourcePath + ")");
                }
            }

            Log("Локальные копии моделей подготовлены в " + _profile.LocalDownloadFolder + ".");
            return localPaths;
        }

        /// <summary>Папка для -d как в Dynamo: C:\temp\revit_models/</summary>
        private static string NormalizeDownloadFolderForTool(string folder)
        {
            string normalized = folder.Trim().Replace('/', '\\').TrimEnd('\\');
            return normalized + "/";
        }

        /// <summary>Копирует модель из обычной файловой структуры во временную рабочую папку.</summary>
        private void CopyModelFromFileSystem(string sourcePath, string localPath)
        {
            try
            {
                if (!File.Exists(sourcePath))
                {
                    throw new FileNotFoundException(
                        "Не найден исходный файл модели:\n" + sourcePath,
                        sourcePath);
                }

                File.Copy(sourcePath, localPath, true);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    "Не удалось скопировать модель из файловой структуры:\n" + sourcePath,
                    exception);
            }
        }

        /// <summary>Запускает RevitServerTool для загрузки модели из RSN в локальную папку.</summary>
        private void RunRevitServerTool(string sourceModelPath, string sourceServer, string destinationFolder)
        {
            string toolPath = _profile.RevitServerToolPath;
            // Аргументы списком — как subprocess.run в Dynamo (без ручной склейки кавычек)
            string[] args =
            {
                "createLocalRVT",
                sourceModelPath.Replace('/', '\\').Trim(),
                "-s",
                sourceServer.Trim(),
                "-d",
                destinationFolder,
                "-o"
            };

            // RevitServerTool пишет пути с кириллицей в OEM-кодовой странице консоли.
            // Без явной кодировки .NET читает stdout/stderr как ANSI → кракозябры в логе.
            Encoding toolEncoding = GetConsoleOemEncoding();
            var startInfo = new ProcessStartInfo
            {
                FileName = toolPath,
                Arguments = BuildCommandLine(args),
                WorkingDirectory = Path.GetDirectoryName(toolPath) ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = toolEncoding,
                StandardErrorEncoding = toolEncoding
            };

            var output = new StringBuilder();
            var error = new StringBuilder();

            using (var process = new Process())
            {
                process.StartInfo = startInfo;
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data != null) output.AppendLine(e.Data);
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null) error.AppendLine(e.Data);
                };

                Log("Команда RevitServerTool: " + toolPath + " " + BuildCommandLine(args));

                if (!process.Start())
                    throw new InvalidOperationException("Не удалось запустить RevitServerTool.exe.");

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();

                string standardOutput = output.ToString().Trim();
                string standardError = error.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(standardOutput))
                    Log("RevitServerTool stdout: " + standardOutput);
                if (!string.IsNullOrWhiteSpace(standardError))
                    Log("RevitServerTool stderr: " + standardError, true);

                bool failedByText =
                    ContainsIgnoreCase(standardOutput, "Cannot create the local model") ||
                    ContainsIgnoreCase(standardOutput, "Failed") ||
                    ContainsIgnoreCase(standardError, "Cannot create the local model") ||
                    ContainsIgnoreCase(standardError, "Failed");

                if (process.ExitCode != 0 || failedByText)
                {
                    string details = !string.IsNullOrWhiteSpace(standardError)
                        ? standardError
                        : standardOutput;
                    throw new InvalidOperationException(
                        "RevitServerTool не смог создать локальную копию модели." +
                        (string.IsNullOrWhiteSpace(details) ? "" : "\n" + details) +
                        "\nСервер: " + sourceServer +
                        "\nПуть на RSN: " + sourceModelPath +
                        "\nПапка: " + destinationFolder);
                }
            }
        }

        /// <summary>
        /// OEM code page текущего языка Windows (обычно CP866 для ru-RU).
        /// Нужна для корректного чтения stdout/stderr консольных утилит Autodesk.
        /// </summary>
        private static Encoding GetConsoleOemEncoding()
        {
#if !NETFRAMEWORK
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
            try
            {
                int oemCodePage = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                return Encoding.GetEncoding(oemCodePage);
            }
            catch (ArgumentException)
            {
                try
                {
                    return Encoding.GetEncoding(866);
                }
                catch (ArgumentException)
                {
                    return Encoding.Default;
                }
            }
        }

        /// <summary>
        /// Экранирование аргументов как у Python subprocess / .NET ArgumentList:
        /// хвостовой \ перед " не ломает следующий аргумент.
        /// </summary>
        private static string BuildCommandLine(IEnumerable<string> arguments)
        {
            var sb = new StringBuilder();
            foreach (string argument in arguments)
            {
                if (sb.Length > 0)
                    sb.Append(' ');

                AppendEscapedArgument(sb, argument ?? string.Empty);
            }

            return sb.ToString();
        }

        private static void AppendEscapedArgument(StringBuilder sb, string argument)
        {
            argument ??= string.Empty;

            // Уже в кавычках — не трогаем
            if (argument.Length >= 2 && argument[0] == '"' && argument[argument.Length - 1] == '"')
            {
                sb.Append(argument);
                return;
            }

            // Пути (слэши) и значения с пробелами — всегда в кавычках
            bool needsQuotes = false;
            for (int i = 0; i < argument.Length; i++)
            {
                char c = argument[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\v' || c == '"' ||
                    c == '\\' || c == '/')
                {
                    needsQuotes = true;
                    break;
                }
            }

            if (!needsQuotes)
            {
                sb.Append(argument);
                return;
            }

            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < argument.Length; i++)
            {
                char c = argument[i];
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }

                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }

            // Перед закрывающей кавычкой удваиваем хвостовые \
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);

            sb.Append('"');
        }

        private void RepathExternalLinks(Dictionary<string, string> localPaths, List<LinkCopyRow> links)
        {
            // Один Read/Write TransmissionData на модель, а не на каждую строку связей.
            foreach (IGrouping<string, LinkCopyRow> group in links.GroupBy(
                l => l.ModelName, StringComparer.OrdinalIgnoreCase))
            {
                string modelName = group.Key;
                if (!localPaths.TryGetValue(modelName, out string? localPath) ||
                    string.IsNullOrWhiteSpace(localPath))
                {
                    Log("Для замены связей не найдена модель " + modelName + ".", true);
                    continue;
                }

                try
                {
                    ModelPath modelPath = new FilePath(localPath);
                    TransmissionData? transmissionData = TransmissionData.ReadTransmissionData(modelPath);

                    if (transmissionData == null)
                    {
                        Log("В модели " + modelName + " отсутствуют данные о связях.", true);
                        continue;
                    }

                    bool changed = false;
                    var replaced = new List<string>();
                    var missing = new List<string>();

                    foreach (LinkCopyRow link in group)
                    {
                        bool linkMatched = false;
                        foreach (ElementId referenceId in transmissionData.GetAllExternalFileReferenceIds())
                        {
                            ExternalFileReference? reference =
                                transmissionData.GetLastSavedReferenceData(referenceId);
                            if (reference == null)
                                continue;

                            if (!TryGetReferenceUserPaths(reference, out string absolutePath, out string storedPath))
                                continue;

                            if (!LinkPathsMatch(absolutePath, link.OldPath) &&
                                !LinkPathsMatch(storedPath, link.OldPath))
                            {
                                continue;
                            }

                            ModelPath newPath =
                                ModelPathUtils.ConvertUserVisiblePathToModelPath(link.NewPath);
                            transmissionData.SetDesiredReferenceData(
                                referenceId, newPath, ResolveLinkPathType(link.NewPath), true);
                            changed = true;
                            linkMatched = true;
                            replaced.Add(link.OldPath + " → " + link.NewPath);
                            break;
                        }

                        if (!linkMatched)
                            missing.Add(link.OldPath);
                    }

                    if (changed)
                    {
                        transmissionData.IsTransmitted = true;
                        TransmissionData.WriteTransmissionData(modelPath, transmissionData);
                        Log(
                            "В модели " + modelName + " заменены связи (" +
                            replaced.Count + "):\n" + string.Join("\n", replaced));
                    }

                    foreach (string oldPath in missing)
                    {
                        Log(
                            "В модели " + modelName + " не найдена связь " + oldPath + ".",
                            true);
                    }
                }
                catch (Exception exception)
                {
                    Log("Ошибка замены связей в " + modelName + ": " + exception, true);
                }
            }
        }

        private static bool TryGetReferenceUserPaths(
            ExternalFileReference reference,
            out string absolutePath,
            out string storedPath)
        {
            absolutePath = string.Empty;
            storedPath = string.Empty;

            try
            {
                ModelPath? abs = reference.GetAbsolutePath();
                if (abs != null)
                    absolutePath = ModelPathUtils.ConvertModelPathToUserVisiblePath(abs) ?? string.Empty;
            }
            catch
            {
                // Absolute может быть недоступен для некоторых типов ссылок
            }

            try
            {
                ModelPath? path = reference.GetPath();
                if (path != null)
                    storedPath = ModelPathUtils.ConvertModelPathToUserVisiblePath(path) ?? string.Empty;
            }
            catch
            {
                // Relative/server path
            }

            return !string.IsNullOrWhiteSpace(absolutePath) || !string.IsNullOrWhiteSpace(storedPath);
        }

        private void OpenDetachAndSave(string localPath, string targetPath, bool audit)
        {
            SaveAsOptions saveOptions = CreateSaveAsOptions();
            ModelPath localModelPath =
                ModelPathUtils.ConvertUserVisiblePathToModelPath(localPath);
            string modelName = Path.GetFileName(localPath);

            Document? document = null;
            try
            {
                try
                {
                    OpenOptions detachedOptions = CreateOpenOptions(
                        DetachFromCentralOption.DetachAndPreserveWorksets, audit);
                    document = _application.OpenDocumentFile(localModelPath, detachedOptions);
                    document.SaveAs(localPath, saveOptions);
                    Log("Модель " + modelName + " отсоединена.");
                }
                catch (Exception detachException)
                {
                    throw WrapStageException(
                        "отсоединение (detach)", modelName, detachException);
                }
            }
            finally
            {
                document?.Close(false);
            }

            document = null;
            try
            {
                OpenOptions normalOptions = CreateOpenOptions(
                    DetachFromCentralOption.DoNotDetach, audit);
                document = _application.OpenDocumentFile(localModelPath, normalOptions);

                EnsureTargetDirectoryExists(targetPath);
                EnsureRsnTargetFolderExists(targetPath);
                ModelPath targetModelPath =
                    ModelPathUtils.ConvertUserVisiblePathToModelPath(targetPath);

                try
                {
                    document.SaveAs(targetModelPath, saveOptions);
                }
                catch (Exception saveException)
                {
                    throw WrapStageException(
                        "сохранение на целевой путь",
                        modelName,
                        EnhanceTargetSaveException(targetPath, saveException));
                }

                Log("Модель сохранена по пути " + targetPath + ".");
            }
            finally
            {
                document?.Close(false);
            }
        }

        private static OpenOptions CreateOpenOptions(DetachFromCentralOption detachOption, bool audit)
        {
            var options = new OpenOptions
            {
                DetachFromCentralOption = detachOption,
                Audit = audit
            };
            options.SetOpenWorksetsConfiguration(
                new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets));
            return options;
        }

        private static SaveAsOptions CreateSaveAsOptions()
        {
            var options = new SaveAsOptions { OverwriteExistingFile = true };
            var worksharingOptions = new WorksharingSaveAsOptions { SaveAsCentral = true };
            options.SetWorksharingOptions(worksharingOptions);
            return options;
        }

        private static string GetModelName(string sourcePath)
        {
            string normalized = sourcePath.Replace('/', '\\').TrimEnd('\\');
            int separatorIndex = normalized.LastIndexOf('\\');
            string name = separatorIndex >= 0
                ? normalized.Substring(separatorIndex + 1)
                : normalized;

            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException(
                    "Не удалось определить имя модели из пути " + sourcePath + ".");

            return name;
        }

        private static bool PathsEqual(string first, string second) =>
            string.Equals(
                NormalizePathForCompare(first),
                NormalizePathForCompare(second),
                StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Сравнение путей связей с учётом:
        /// - разного регистра/слэшей;
        /// - RSN host vs IP (сравниваем относительную часть после сервера);
        /// - относительного пути vs абсолютного (суффикс / имя файла + хвост папок).
        /// </summary>
        private static bool LinkPathsMatch(string currentPath, string expectedPath)
        {
            if (string.IsNullOrWhiteSpace(currentPath) || string.IsNullOrWhiteSpace(expectedPath))
                return false;

            if (PathsEqual(currentPath, expectedPath))
                return true;

            string left = NormalizePathForCompare(currentPath);
            string right = NormalizePathForCompare(expectedPath);
            if (left.Length == 0 || right.Length == 0)
                return false;

            // RSN://host/a/b.rvt vs RSN://10.0.0.1/a/b.rvt — сравниваем относительный путь.
            if (CopyFromRsnCsvIO.TrySplitRsnPath(currentPath, out _, out string leftRel) &&
                CopyFromRsnCsvIO.TrySplitRsnPath(expectedPath, out _, out string rightRel))
            {
                if (PathsEqual(leftRel, rightRel))
                    return true;
            }

            // Один путь RSN, второй — относительный хвост без префикса сервера.
            if (CopyFromRsnCsvIO.TrySplitRsnPath(currentPath, out _, out string currentRel) &&
                !CopyFromRsnCsvIO.TrySplitRsnPath(expectedPath, out _, out _) &&
                !IsFileSystemPath(expectedPath))
            {
                if (PathsEqual(currentRel, expectedPath))
                    return true;
            }

            if (CopyFromRsnCsvIO.TrySplitRsnPath(expectedPath, out _, out string expectedRel) &&
                !CopyFromRsnCsvIO.TrySplitRsnPath(currentPath, out _, out _) &&
                !IsFileSystemPath(currentPath))
            {
                if (PathsEqual(expectedRel, currentPath))
                    return true;
            }

            // Относительный vs абсолютный: один путь — суффикс другого.
            if (left.EndsWith(right, StringComparison.OrdinalIgnoreCase) ||
                right.EndsWith(left, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string NormalizePathForCompare(string path)
        {
            string normalized = (path ?? string.Empty).Trim().Replace('/', '\\');
            while (normalized.EndsWith("\\", StringComparison.Ordinal) &&
                   !normalized.EndsWith(":\\", StringComparison.Ordinal))
            {
                normalized = normalized.TrimEnd('\\');
            }

            return normalized;
        }

        /// <summary>Определяет, что путь указывает на обычную файловую систему, а не на RSN.</summary>
        private static bool IsFileSystemPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string trimmed = path.Trim();
            return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                   trimmed.StartsWith("//", StringComparison.Ordinal) ||
                   Path.IsPathRooted(trimmed);
        }

        /// <summary>Определяет, что путь должен обрабатываться как RSN.</summary>
        private static bool UsesRsnPath(string path) =>
            !string.IsNullOrWhiteSpace(path) && !IsFileSystemPath(path);

        /// <summary>Определяет, что путь на RSN задан относительно сервера из настроек профиля.</summary>
        private static bool UsesRelativeRsnPath(string path) =>
            UsesRsnPath(path) &&
            !CopyFromRsnCsvIO.TrySplitRsnPath(path ?? string.Empty, out _, out _);

        private static bool ContainsIgnoreCase(string text, string value) =>
            !string.IsNullOrEmpty(text) &&
            text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Преобразует источник модели в рабочий формат для RSN или файловой системы.</summary>
        private ModelCopyRow CreateModelRow(string sourcePath, string targetPath)
        {
            string modelName = GetModelName(sourcePath);
            string resolvedSourcePath = ResolveSourcePath(
                sourcePath,
                out string sourceServer,
                out bool isFileSystemSource);

            return new ModelCopyRow(
                sourcePath,
                targetPath,
                modelName,
                resolvedSourcePath,
                sourceServer,
                isFileSystemSource);
        }

        /// <summary>Разрешает исходный путь модели с учётом RSN и обычных файловых путей.</summary>
        private string ResolveSourcePath(
            string sourcePath,
            out string sourceServer,
            out bool isFileSystemSource)
        {
            string trimmed = (sourcePath ?? string.Empty).Trim();
            sourceServer = string.Empty;

            if (IsFileSystemPath(trimmed))
            {
                isFileSystemSource = true;
                return Path.GetFullPath(trimmed);
            }

            isFileSystemSource = false;
            if (CopyFromRsnCsvIO.TrySplitRsnPath(trimmed, out string rsnServer, out string rsnRelativePath))
            {
                sourceServer = rsnServer;
                return NormalizeRelativeRsnPath(rsnRelativePath);
            }

            if (!_profile.UseSourceRevitServer)
                throw new InvalidOperationException(
                    "Для относительного исходного пути на RSN включите флаг «Revit Server».");

            sourceServer = (_profile.SourceServer ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(sourceServer))
                throw new InvalidOperationException("Укажите исходный сервер RSN на вкладке «Модели».");

            return NormalizeRelativeRsnPath(trimmed);
        }

        /// <summary>Приводит относительный путь модели на RSN к формату с прямыми слэшами.</summary>
        private static string NormalizeRelativeRsnPath(string path)
        {
            string normalized = (path ?? string.Empty).Trim().TrimStart('\\', '/').Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized))
            {
                throw new InvalidDataException(
                    "Не удалось определить путь модели на RSN.");
            }

            return normalized;
        }

        /// <summary>Создаёт папку назначения, если целевой путь указывает на файловую систему.</summary>
        private static void EnsureTargetDirectoryExists(string targetPath)
        {
            if (!IsFileSystemPath(targetPath))
                return;

            string? directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(directory))
                return;

            Directory.CreateDirectory(directory);
        }

        /// <summary>
        /// Предварительные проверки до долгой загрузки моделей:
        /// сервер, source exists, длина имени, диск, lock, версия tool.
        /// </summary>
        private void RunPreflightChecks(List<ModelCopyRow> models)
        {
            Log("Предварительные проверки...");
            string year = _application.VersionNumber;
            var blockers = new List<string>();

            CheckRevitServerToolVersion(blockers);
            CheckLocalDiskSpace(blockers);

            var serverCache =
                new Dictionary<string, RsnAdminRestClient.RestResult<RsnAdminRestClient.ServerProperties>>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (ModelCopyRow model in models)
            {
                if (!model.IsFileSystemSource)
                    PreflightSourceModel(model, year, serverCache, blockers);

                string targetPath = ResolveTargetPath(model.TargetPath);
                if (!IsFileSystemPath(targetPath))
                    PreflightTargetModel(model, targetPath, year, serverCache, blockers);
            }

            if (blockers.Count == 0)
            {
                Log("Предварительные проверки пройдены.");
                return;
            }

            string message =
                "Предварительные проверки не пройдены:" + Environment.NewLine +
                string.Join(Environment.NewLine, blockers.Select(b => "• " + b));
            throw new InvalidOperationException(message);
        }

        private void CheckRevitServerToolVersion(List<string> blockers)
        {
            bool needsTool = _profile.Models.Any(m => UsesRsnPath(m.SourcePath));
            if (!needsTool)
                return;

            string toolPath = _profile.RevitServerToolPath;
            if (string.IsNullOrWhiteSpace(toolPath) || !File.Exists(toolPath))
                return;

            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(toolPath);
                string productMajor = (info.ProductMajorPart > 0
                    ? info.ProductMajorPart
                    : info.FileMajorPart).ToString(CultureInfo.InvariantCulture);
                string revitYear = _application.VersionNumber;
                if (!string.IsNullOrWhiteSpace(productMajor) &&
                    !string.Equals(productMajor, revitYear, StringComparison.OrdinalIgnoreCase) &&
                    // Иногда ProductVersion = 25.x при Revit 2025
                    !(revitYear.Length == 4 &&
                      productMajor == revitYear.Substring(2)))
                {
                    blockers.Add(
                        "RevitServerTool версии " + (info.ProductVersion ?? productMajor) +
                        ", а открыт Revit " + revitYear +
                        ". Укажите tool той же версии Revit.");
                }
            }
            catch (Exception ex)
            {
                Log("Не удалось проверить версию RevitServerTool: " + ex.Message, true);
            }
        }

        private void CheckLocalDiskSpace(List<string> blockers)
        {
            try
            {
                string folder = Path.GetFullPath(_profile.LocalDownloadFolder);
                string? root = Path.GetPathRoot(folder);
                if (string.IsNullOrWhiteSpace(root))
                    return;

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    return;

                // Минимум 1 ГБ свободных — иначе крупные RVT часто падают на середине.
                const long minFreeBytes = 1L * 1024 * 1024 * 1024;
                if (drive.AvailableFreeSpace < minFreeBytes)
                {
                    blockers.Add(
                        "Недостаточно места в папке загрузки " + folder +
                        ": свободно " + FormatBytes(drive.AvailableFreeSpace) +
                        ", рекомендуется не менее 1 ГБ.");
                }
            }
            catch (Exception ex)
            {
                Log("Не удалось проверить локальный диск: " + ex.Message, true);
            }
        }

        private void PreflightSourceModel(
            ModelCopyRow model,
            string year,
            Dictionary<string, RsnAdminRestClient.RestResult<RsnAdminRestClient.ServerProperties>> serverCache,
            List<string> blockers)
        {
            string server = model.SourceServer;
            EnsureServerReachable(server, year, serverCache, blockers);

            string relative = NormalizeRelativeRsnPath(model.ResolvedSourcePath);
            SplitRelativeModelPath(relative, out string folder, out string fileName);

            RsnAdminRestClient.RestResult<RsnAdminRestClient.ModelInfo?> found =
                RsnAdminRestClient.TryFindModelInFolder(server, year, folder, fileName);

            if (!found.Success)
            {
                if (found.Kind == RsnAdminRestClient.AccessKind.Unauthorized)
                {
                    blockers.Add(
                        "Нет прав на чтение исходной модели " + model.ModelName +
                        " на сервере " + server + ".");
                }
                else if (found.Kind == RsnAdminRestClient.AccessKind.Unavailable)
                {
                    // Уже добавлено EnsureServerReachable или warning-only если кэш не сработал
                    Log("Preflight source: " + found.Error, true);
                }
                else
                {
                    Log("Не удалось проверить исходную модель " + model.ModelName +
                        " на RSN: " + found.Error, true);
                }

                return;
            }

            if (found.Kind == RsnAdminRestClient.AccessKind.NotFound || found.Value == null)
            {
                blockers.Add(
                    "На RSN нет исходного файла " +
                    RsnAdminRestClient.FormatRsnPath(server, relative) + ".");
            }
        }

        private void PreflightTargetModel(
            ModelCopyRow model,
            string targetPath,
            string year,
            Dictionary<string, RsnAdminRestClient.RestResult<RsnAdminRestClient.ServerProperties>> serverCache,
            List<string> blockers)
        {
            if (!CopyFromRsnCsvIO.TrySplitRsnPath(targetPath, out string server, out string relativePath))
                return;

            EnsureServerReachable(server, year, serverCache, blockers);

            string relative = NormalizeRelativeRsnPath(relativePath);
            SplitRelativeModelPath(relative, out string folder, out string fileName);

            if (serverCache.TryGetValue(server, out var propsResult) &&
                propsResult.Success &&
                propsResult.Value != null)
            {
                int maxName = propsResult.Value.MaximumModelNameLength;
                int maxPath = propsResult.Value.MaximumFolderPathLength;
                if (maxName > 0 && fileName.Length > maxName)
                {
                    blockers.Add(
                        "Имя целевого файла «" + fileName + "» — " + fileName.Length +
                        " символов, лимит сервера " + server + " — " + maxName + ".");
                }

                if (maxPath > 0 && folder.Length > maxPath)
                {
                    blockers.Add(
                        "Путь целевой папки «" + folder + "» — " + folder.Length +
                        " символов, лимит сервера " + server + " — " + maxPath + ".");
                }
            }

            if (!string.IsNullOrWhiteSpace(folder))
            {
                var contents = RsnAdminRestClient.TryGetFolderContents(server, year, folder);
                if (!contents.Success)
                {
                    if (contents.Kind == RsnAdminRestClient.AccessKind.Unauthorized)
                    {
                        blockers.Add(
                            "Нет прав на запись/чтение целевой папки " +
                            RsnAdminRestClient.FormatRsnPath(server, folder) + ".");
                    }
                    else if (contents.Kind == RsnAdminRestClient.AccessKind.NotFound)
                    {
                        blockers.Add(
                            "На целевом Revit Server отсутствует папка " +
                            RsnAdminRestClient.FormatRsnPath(server, folder) +
                            " (файл: " + fileName + ").");
                    }
                    else
                    {
                        Log("Не удалось проверить целевую папку для " + model.ModelName +
                            ": " + contents.Error, true);
                    }

                    return;
                }

                if (contents.Value?.DriveFreeSpace is long free && free >= 0 && free < 500L * 1024 * 1024)
                {
                    blockers.Add(
                        "На сервере " + server + " мало места: свободно " +
                        FormatBytes(free) + " (папка " + folder + ").");
                }

                RsnAdminRestClient.ModelInfo? existing = contents.Value?.Models.FirstOrDefault(m =>
                    string.Equals(m.Name, fileName, StringComparison.OrdinalIgnoreCase));
                if (existing != null &&
                    (existing.LockState != 0 || existing.LockUserNames.Count > 0))
                {
                    string users = existing.LockUserNames.Count > 0
                        ? string.Join(", ", existing.LockUserNames.Distinct())
                        : "неизвестный пользователь";
                    blockers.Add(
                        "Целевая модель " +
                        RsnAdminRestClient.FormatRsnPath(server, relative) +
                        " заблокирована (" + users + ").");
                }
            }
        }

        private void EnsureServerReachable(
            string server,
            string year,
            Dictionary<string, RsnAdminRestClient.RestResult<RsnAdminRestClient.ServerProperties>> cache,
            List<string> blockers)
        {
            if (string.IsNullOrWhiteSpace(server))
                return;

            if (!cache.TryGetValue(server, out var result))
            {
                result = RsnAdminRestClient.TryGetServerProperties(server, year);
                cache[server] = result;
            }

            if (result.Success)
                return;

            if (result.Kind == RsnAdminRestClient.AccessKind.Unavailable ||
                result.Kind == RsnAdminRestClient.AccessKind.Unauthorized)
            {
                string message = result.Error ??
                                 ("Сервер " + server + " недоступен.");
                if (!blockers.Contains(message))
                    blockers.Add(message);
            }
            else
            {
                Log("Не удалось получить свойства сервера " + server + ": " + result.Error, true);
            }
        }

        private static void SplitRelativeModelPath(
            string relative,
            out string folder,
            out string fileName)
        {
            string normalized = (relative ?? string.Empty).Trim().TrimStart('/', '\\').Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            if (slash < 0)
            {
                folder = string.Empty;
                fileName = normalized;
                return;
            }

            folder = normalized.Substring(0, slash);
            fileName = normalized.Substring(slash + 1);
        }

        private void ValidateLocalModelCopy(string localPath, string modelName)
        {
            if (!File.Exists(localPath))
            {
                throw new FileNotFoundException(
                    "Не удалось подготовить локальную модель:\n" + localPath +
                    "\nПроверьте исходный путь, доступ к нему и папку загрузки.",
                    localPath);
            }

            var info = new FileInfo(localPath);
            if (info.Length <= 0)
            {
                throw new InvalidDataException(
                    "Локальная копия пуста (0 байт): " + localPath);
            }

            try
            {
                BasicFileInfo basic = BasicFileInfo.Extract(localPath);
                string savedIn = TryGetBasicFileSavedInVersion(basic);
                string revitYear = _application.VersionNumber;
                if (!string.IsNullOrWhiteSpace(savedIn) &&
                    savedIn.IndexOf(revitYear, StringComparison.OrdinalIgnoreCase) < 0 &&
                    !IsCompatibleSavedInVersion(savedIn, revitYear))
                {
                    throw new InvalidOperationException(
                        "Версия модели («" + savedIn + "») не совместима с открытым Revit " +
                        revitYear + " (" + modelName + ").");
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    "Локальная копия повреждена или не читается: " + localPath +
                    "\n" + ex.Message,
                    ex);
            }
        }

        /// <summary>
        /// SavedInVersion/Format отличаются между версиями Revit API — читаем через reflection.
        /// </summary>
        private static string TryGetBasicFileSavedInVersion(BasicFileInfo basic)
        {
            try
            {
                foreach (string propertyName in new[] { "SavedInVersion", "Format", "CurrentVersionSaved" })
                {
                    System.Reflection.PropertyInfo? prop =
                        typeof(BasicFileInfo).GetProperty(propertyName);
                    if (prop == null)
                        continue;

                    object? value = prop.GetValue(basic);
                    if (value != null)
                    {
                        string text = value.ToString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(text))
                            return text;
                    }
                }
            }
            catch
            {
                // Свойство недоступно в этой версии API
            }

            return string.Empty;
        }

        private static bool IsCompatibleSavedInVersion(string savedIn, string revitYear)
        {
            // "2025", "Autodesk Revit 2025", "25.0" и т.п.
            if (revitYear.Length == 4)
            {
                string shortYear = revitYear.Substring(2);
                if (savedIn.IndexOf(shortYear, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static string FormatBytes(long bytes)
        {
            double mb = bytes / (1024.0 * 1024.0);
            if (mb < 1024)
                return mb.ToString("0.#", CultureInfo.InvariantCulture) + " МБ";
            return (mb / 1024.0).ToString("0.##", CultureInfo.InvariantCulture) + " ГБ";
        }

        private static Exception WrapStageException(
            string stage,
            string modelName,
            Exception exception)
        {
            string hint = ClassifyExceptionHint(exception);
            string message =
                "Ошибка обработки " + modelName +
                " [этап: " + stage + "]: " + exception.Message +
                (string.IsNullOrWhiteSpace(hint) ? "" : "\n" + hint);

            return new InvalidOperationException(message, exception);
        }

        private static string ClassifyExceptionHint(Exception exception)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                string name = current.GetType().Name;
                string message = current.Message ?? string.Empty;

                if (name.IndexOf("Unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (message.IndexOf("access", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     message.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return "Подсказка: нет прав доступа к серверу или папке.";
                }

                if (name.IndexOf("Communication", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("could not connect", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "Подсказка: проблема сети или сервер недоступен.";
                }

                if (name.IndexOf("CentralModel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("central", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "Подсказка: проблема worksharing/central-модели (блокировка или состояние на сервере).";
                }

                if (name.IndexOf("FileAccess", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("being used by another", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("locked", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "Подсказка: файл занят другим процессом.";
                }

                if (name.IndexOf("RevitServer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "Подсказка: ошибка Revit Server (папка, права, блокировка или внутренний сбой сервера).";
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// Для целевого RSN-пути проверяет, что родительская папка есть на сервере.
        /// Revit не создаёт промежуточные папки сам — SaveAs тогда даёт невнятную
        /// RevitServerInternalException.
        /// </summary>
        private void EnsureRsnTargetFolderExists(string targetPath)
        {
            if (!CopyFromRsnCsvIO.TrySplitRsnPath(targetPath, out string server, out string relativePath))
                return;

            string relative = NormalizeRelativeRsnPath(relativePath);
            int lastSlash = relative.LastIndexOf('/');
            if (lastSlash <= 0)
                return;

            string folderPath = relative.Substring(0, lastSlash);
            if (!RsnAdminRestClient.TryGetMissingFolder(
                    server,
                    _application.VersionNumber,
                    folderPath,
                    out string? missingFolder,
                    out string? checkError))
            {
                if (!string.IsNullOrWhiteSpace(checkError))
                {
                    if (checkError.IndexOf("Нет прав", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        throw new InvalidOperationException(
                            checkError + "\nЦелевой файл: " + targetPath);
                    }

                    Log("Не удалось проверить папку на целевом RSN: " + checkError, true);
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(missingFolder))
                return;

            throw new InvalidOperationException(
                "На целевом Revit Server отсутствует папка:\n" +
                missingFolder + "\n\n" +
                "Создайте эту папку на сервере и повторите сохранение.\n" +
                "Целевой файл: " + targetPath);
        }

        /// <summary>
        /// Дополняет ошибку SaveAs на RSN явным указанием, если нет целевой папки.
        /// </summary>
        private Exception EnhanceTargetSaveException(string targetPath, Exception saveException)
        {
            if (IsFileSystemPath(targetPath) || !IsLikelyRevitServerSaveError(saveException))
                return saveException;

            string baseMessage = saveException.Message;
            if (CopyFromRsnCsvIO.TrySplitRsnPath(targetPath, out string server, out string relativePath))
            {
                string relative = NormalizeRelativeRsnPath(relativePath);
                int lastSlash = relative.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    string folderPath = relative.Substring(0, lastSlash);
                    if (RsnAdminRestClient.TryGetMissingFolder(
                            server,
                            _application.VersionNumber,
                            folderPath,
                            out string? missingFolder,
                            out string? checkError))
                    {
                        if (!string.IsNullOrWhiteSpace(missingFolder))
                        {
                            return new InvalidOperationException(
                                "Не удалось сохранить модель на Revit Server: " + baseMessage +
                                "\n\nНа целевом сервере отсутствует папка:\n" +
                                missingFolder + "\n\n" +
                                "Создайте эту папку на сервере и повторите.\n" +
                                "Целевой файл: " + targetPath,
                                saveException);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(checkError) &&
                             checkError.IndexOf("Нет прав", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return new InvalidOperationException(
                            "Не удалось сохранить модель на Revit Server: " + baseMessage +
                            "\n\n" + checkError + "\nЦелевой файл: " + targetPath,
                            saveException);
                    }
                }
            }

            return new InvalidOperationException(
                "Не удалось сохранить модель на Revit Server: " + baseMessage + "\n\n" +
                "Частая причина — отсутствует целевая папка на сервере, нет прав на запись " +
                "или модель заблокирована. Проверьте путь:\n" + targetPath,
                saveException);
        }

        private static bool IsLikelyRevitServerSaveError(Exception exception)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                string name = current.GetType().Name;
                if (name.IndexOf("RevitServer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("CentralModel", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                string message = current.Message ?? string.Empty;
                if (message.IndexOf("server", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("RSN", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Определяет тип пути связи для сохранения в TransmissionData.</summary>
        private static PathType ResolveLinkPathType(string path) =>
            IsFileSystemPath(path) ? PathType.Absolute : PathType.Server;

        // Полный RSN-путь нормализуем, относительный собираем из целевого сервера.
        private string ResolveTargetPath(string targetPath)
        {
            string trimmed = (targetPath ?? string.Empty).Trim();
            if (CopyFromRsnCsvIO.TrySplitRsnPath(trimmed, out string rsnServer, out string rsnRelativePath))
                return "RSN://" + rsnServer + "/" + NormalizeRelativeRsnPath(rsnRelativePath);

            if (IsFileSystemPath(trimmed))
                return Path.GetFullPath(trimmed);

            if (!_profile.UseTargetRevitServer)
                throw new InvalidOperationException(
                    "Для относительного целевого пути на RSN включите флаг «Revit Server».");

            string server = (_profile.TargetServer ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(server))
                throw new InvalidOperationException("Укажите целевой сервер RSN на вкладке «Модели».");

            string relative = NormalizeRelativeRsnPath(trimmed);
            return "RSN://" + server + "/" + relative;
        }

        private void DeleteOldLogs()
        {
            try
            {
                foreach (string file in Directory.GetFiles(
                    _profile.LocalDownloadFolder, "CopyFiles2RSN_*.log"))
                {
                    if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-14))
                        File.Delete(file);
                }
            }
            catch (Exception exception)
            {
                Log("Не удалось удалить старые журналы: " + exception.Message, true);
            }
        }

        private void Log(string message, bool isError = false) => _log(message, isError);

        public static void LogStatic(string folder, string message, bool isError = false)
        {
            Directory.CreateDirectory(folder);
            string filePath = Path.Combine(
                folder, "CopyFiles2RSN_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            string level = isError ? "ERROR" : "INFO";
            File.AppendAllText(
                filePath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                " - " + level + " - " + message + Environment.NewLine,
                Encoding.UTF8);
        }

        private sealed class ModelCopyRow
        {
            public ModelCopyRow(
                string sourcePath,
                string targetPath,
                string modelName,
                string resolvedSourcePath,
                string sourceServer,
                bool isFileSystemSource)
            {
                SourcePath = sourcePath;
                TargetPath = targetPath;
                ModelName = modelName;
                ResolvedSourcePath = resolvedSourcePath;
                SourceServer = sourceServer;
                IsFileSystemSource = isFileSystemSource;
            }

            public string SourcePath { get; }
            public string TargetPath { get; }
            public string ModelName { get; }
            public string ResolvedSourcePath { get; }
            public string SourceServer { get; }
            public bool IsFileSystemSource { get; }
        }

        private sealed class LinkCopyRow
        {
            public LinkCopyRow(string modelName, string oldPath, string newPath)
            {
                ModelName = modelName;
                OldPath = oldPath;
                NewPath = newPath;
            }

            public string ModelName { get; }
            public string OldPath { get; }
            public string NewPath { get; }
        }
    }
}
