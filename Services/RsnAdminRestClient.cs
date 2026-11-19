using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SP_CopyFromRSN.Services
{
    /// <summary>
    /// Клиент Revit Server Admin REST API
    /// (serverProperties / folder contents / наличие ошибок доступа).
    /// </summary>
    public static class RsnAdminRestClient
    {
        public const int DefaultTimeoutMs = 8000;

        public enum AccessKind
        {
            Ok,
            NotFound,
            Unauthorized,
            Unavailable,
            Unknown
        }

        public sealed class ServerProperties
        {
            public int MaximumFolderPathLength { get; set; }
            public int MaximumModelNameLength { get; set; }
        }

        public sealed class ModelInfo
        {
            public string Name { get; set; } = string.Empty;
            public int LockState { get; set; }
            public List<string> LockUserNames { get; set; } = new List<string>();
        }

        public sealed class FolderContents
        {
            public string Path { get; set; } = string.Empty;
            public long? DriveFreeSpace { get; set; }
            public long? DriveSpace { get; set; }
            public List<string> FolderNames { get; set; } = new List<string>();
            public List<ModelInfo> Models { get; set; } = new List<ModelInfo>();
        }

        public sealed class RestResult<T>
        {
            public bool Success { get; set; }
            public AccessKind Kind { get; set; } = AccessKind.Unknown;
            public T? Value { get; set; }
            public string? Error { get; set; }
            public string? Url { get; set; }
        }

        /// <summary>Убирает порт данных (:42000) — Admin REST обычно на 80/443.</summary>
        public static string GetHttpHost(string server)
        {
            string host = (server ?? string.Empty).Trim();
            int colon = host.LastIndexOf(':');
            if (colon > 0 &&
                colon < host.Length - 1 &&
                host.IndexOf(']') < 0 &&
                int.TryParse(host.Substring(colon + 1), out _))
            {
                host = host.Substring(0, colon);
            }

            return host;
        }

        public static string FormatRsnPath(string server, string relativePath)
        {
            string rel = (relativePath ?? string.Empty).Trim().TrimStart('/', '\\').Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(rel))
                return "RSN://" + server;
            return "RSN://" + server + "/" + rel;
        }

        public static RestResult<ServerProperties> TryGetServerProperties(string server, string revitYear)
        {
            string httpHost = GetHttpHost(server);
            string url = BuildServiceUrl(httpHost, revitYear, "serverProperties");
            RestResult<string> raw = TryGetJson(url);
            if (!raw.Success || string.IsNullOrWhiteSpace(raw.Value))
            {
                return new RestResult<ServerProperties>
                {
                    Success = false,
                    Kind = raw.Kind,
                    Error = FormatAccessError(server, raw),
                    Url = raw.Url
                };
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw.Value);
                JsonElement root = doc.RootElement;
                var props = new ServerProperties
                {
                    MaximumFolderPathLength = ReadInt(root, "MaximumFolderPathLength", 119),
                    MaximumModelNameLength = ReadInt(root, "MaximumModelNameLength", 40)
                };
                return new RestResult<ServerProperties>
                {
                    Success = true,
                    Kind = AccessKind.Ok,
                    Value = props,
                    Url = raw.Url
                };
            }
            catch (Exception ex)
            {
                return new RestResult<ServerProperties>
                {
                    Success = false,
                    Kind = AccessKind.Unknown,
                    Error = "Не удалось разобрать serverProperties: " + ex.Message,
                    Url = raw.Url
                };
            }
        }

        public static RestResult<FolderContents> TryGetFolderContents(
            string server,
            string revitYear,
            string relativeFolder)
        {
            string httpHost = GetHttpHost(server);
            string restPath = EncodeFolderPath(relativeFolder);
            string url = BuildServiceUrl(httpHost, revitYear, restPath + "/contents");
            RestResult<string> raw = TryGetJson(url);
            if (!raw.Success || string.IsNullOrWhiteSpace(raw.Value))
            {
                return new RestResult<FolderContents>
                {
                    Success = false,
                    Kind = raw.Kind,
                    Error = FormatAccessError(server, raw, relativeFolder),
                    Url = raw.Url
                };
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw.Value);
                JsonElement root = doc.RootElement;
                var contents = new FolderContents
                {
                    Path = ReadString(root, "Path"),
                    DriveFreeSpace = ReadLongNullable(root, "DriveFreeSpace"),
                    DriveSpace = ReadLongNullable(root, "DriveSpace")
                };

                if (root.TryGetProperty("Folders", out JsonElement folders) &&
                    folders.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement folder in folders.EnumerateArray())
                    {
                        string name = ReadString(folder, "Name");
                        if (!string.IsNullOrWhiteSpace(name))
                            contents.FolderNames.Add(name);
                    }
                }

                if (root.TryGetProperty("Models", out JsonElement models) &&
                    models.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement model in models.EnumerateArray())
                    {
                        var info = new ModelInfo
                        {
                            Name = ReadString(model, "Name"),
                            LockState = ReadInt(model, "LockState", 0)
                        };

                        if (model.TryGetProperty("ModelLocksInProgress", out JsonElement locks) &&
                            locks.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement lockItem in locks.EnumerateArray())
                            {
                                string user = ReadString(lockItem, "UserName");
                                if (!string.IsNullOrWhiteSpace(user))
                                    info.LockUserNames.Add(user);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(info.Name))
                            contents.Models.Add(info);
                    }
                }

                return new RestResult<FolderContents>
                {
                    Success = true,
                    Kind = AccessKind.Ok,
                    Value = contents,
                    Url = raw.Url
                };
            }
            catch (Exception ex)
            {
                return new RestResult<FolderContents>
                {
                    Success = false,
                    Kind = AccessKind.Unknown,
                    Error = "Не удалось разобрать contents: " + ex.Message,
                    Url = raw.Url
                };
            }
        }

        public static RestResult<bool> TryFolderExists(
            string server,
            string revitYear,
            string relativeFolder)
        {
            RestResult<FolderContents> contents = TryGetFolderContents(server, revitYear, relativeFolder);
            if (contents.Success)
            {
                return new RestResult<bool>
                {
                    Success = true,
                    Kind = AccessKind.Ok,
                    Value = true,
                    Url = contents.Url
                };
            }

            if (contents.Kind == AccessKind.NotFound)
            {
                return new RestResult<bool>
                {
                    Success = true,
                    Kind = AccessKind.NotFound,
                    Value = false,
                    Url = contents.Url
                };
            }

            return new RestResult<bool>
            {
                Success = false,
                Kind = contents.Kind,
                Error = contents.Error,
                Url = contents.Url
            };
        }

        public static RestResult<ModelInfo?> TryFindModelInFolder(
            string server,
            string revitYear,
            string relativeFolder,
            string modelFileName)
        {
            RestResult<FolderContents> contents = TryGetFolderContents(server, revitYear, relativeFolder);
            if (!contents.Success || contents.Value == null)
            {
                return new RestResult<ModelInfo?>
                {
                    Success = false,
                    Kind = contents.Kind,
                    Error = contents.Error,
                    Url = contents.Url
                };
            }

            ModelInfo? match = contents.Value.Models.FirstOrDefault(m =>
                string.Equals(m.Name, modelFileName, StringComparison.OrdinalIgnoreCase));

            return new RestResult<ModelInfo?>
            {
                Success = true,
                Kind = match == null ? AccessKind.NotFound : AccessKind.Ok,
                Value = match,
                Url = contents.Url
            };
        }

        /// <summary>
        /// Первая отсутствующая папка в цепочке родителей.
        /// Success=true и MissingFolder=null — все папки есть.
        /// </summary>
        public static bool TryGetMissingFolder(
            string server,
            string revitYear,
            string relativeFolderPath,
            out string? missingFolderRsnPath,
            out string? checkError)
        {
            missingFolderRsnPath = null;
            checkError = null;

            string folderPath = (relativeFolderPath ?? string.Empty).Trim().TrimStart('/', '\\').Replace('\\', '/');
            string[] parts = folderPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return true;

            var prefix = new List<string>();
            foreach (string part in parts)
            {
                prefix.Add(part);
                string partial = string.Join("/", prefix);
                RestResult<bool> exists = TryFolderExists(server, revitYear, partial);
                if (!exists.Success)
                {
                    checkError = exists.Error;
                    return false;
                }

                if (exists.Kind == AccessKind.Unauthorized)
                {
                    checkError = exists.Error ??
                                 ("Нет прав на чтение папки " + FormatRsnPath(server, partial));
                    return false;
                }

                if (!exists.Value)
                {
                    missingFolderRsnPath = FormatRsnPath(server, partial);
                    return true;
                }
            }

            return true;
        }

        public static string DescribeAccessKind(AccessKind kind) =>
            kind switch
            {
                AccessKind.Ok => "ok",
                AccessKind.NotFound => "не найдено",
                AccessKind.Unauthorized => "нет прав",
                AccessKind.Unavailable => "сервер недоступен",
                _ => "неизвестно"
            };

        private static string BuildServiceUrl(string httpHost, string revitYear, string relativeServicePath)
        {
            return "http://" + httpHost +
                   "/RevitServerAdminRESTService" + revitYear +
                   "/AdminRESTService.svc/" + relativeServicePath.TrimStart('/');
        }

        private static string EncodeFolderPath(string relativeFolder)
        {
            string trimmed = (relativeFolder ?? string.Empty).Trim().TrimStart('/', '\\');
            if (string.IsNullOrWhiteSpace(trimmed))
                return "|";

            return string.Join(
                "|",
                trimmed.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(Uri.EscapeDataString));
        }

        private static RestResult<string> TryGetJson(string url)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = DefaultTimeoutMs;
                request.ReadWriteTimeout = DefaultTimeoutMs;
                request.Accept = "application/json";
                request.Headers["User-Name"] = Environment.UserName;
                request.Headers["User-Machine-Name"] = Environment.MachineName;
                request.Headers["Operation-GUID"] = Guid.NewGuid().ToString();

                using var response = (HttpWebResponse)request.GetResponse();
                using var stream = response.GetResponseStream();
                using var reader = new StreamReader(
                    stream ?? Stream.Null,
                    Encoding.UTF8);
                string body = reader.ReadToEnd();

                return new RestResult<string>
                {
                    Success = response.StatusCode == HttpStatusCode.OK,
                    Kind = response.StatusCode == HttpStatusCode.OK ? AccessKind.Ok : AccessKind.Unknown,
                    Value = body,
                    Url = url,
                    Error = response.StatusCode == HttpStatusCode.OK
                        ? null
                        : "HTTP " + (int)response.StatusCode + " " + response.StatusCode
                };
            }
            catch (WebException webException)
            {
                var httpResponse = webException.Response as HttpWebResponse;
                if (httpResponse != null)
                {
                    using (httpResponse)
                    {
                        AccessKind kind = httpResponse.StatusCode switch
                        {
                            HttpStatusCode.NotFound => AccessKind.NotFound,
                            HttpStatusCode.Unauthorized => AccessKind.Unauthorized,
                            HttpStatusCode.Forbidden => AccessKind.Unauthorized,
                            _ => AccessKind.Unknown
                        };

                        return new RestResult<string>
                        {
                            Success = false,
                            Kind = kind,
                            Error = "HTTP " + (int)httpResponse.StatusCode + " " + httpResponse.StatusCode,
                            Url = url
                        };
                    }
                }

                return new RestResult<string>
                {
                    Success = false,
                    Kind = AccessKind.Unavailable,
                    Error = webException.Message,
                    Url = url
                };
            }
            catch (Exception exception)
            {
                return new RestResult<string>
                {
                    Success = false,
                    Kind = AccessKind.Unavailable,
                    Error = exception.Message,
                    Url = url
                };
            }
        }

        private static string FormatAccessError(
            string server,
            RestResult<string> raw,
            string? folder = null)
        {
            string target = string.IsNullOrWhiteSpace(folder)
                ? ("сервер " + server)
                : FormatRsnPath(server, folder);

            return raw.Kind switch
            {
                AccessKind.Unauthorized => "Нет прав на доступ к " + target +
                                           (string.IsNullOrWhiteSpace(raw.Error) ? "" : " (" + raw.Error + ")"),
                AccessKind.NotFound => "Не найдено: " + target,
                AccessKind.Unavailable => "Сервер " + server + " недоступен" +
                                          (string.IsNullOrWhiteSpace(raw.Error) ? "" : ": " + raw.Error),
                _ => "Ошибка REST для " + target +
                     (string.IsNullOrWhiteSpace(raw.Error) ? "" : ": " + raw.Error)
            };
        }

        private static int ReadInt(JsonElement element, string name, int fallback)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int i))
                return i;
            if (value.ValueKind == JsonValueKind.String &&
                int.TryParse(value.GetString(), out int parsed))
                return parsed;
            return fallback;
        }

        private static long? ReadLongNullable(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long l))
                return l;
            if (value.ValueKind == JsonValueKind.String &&
                long.TryParse(value.GetString(), out long parsed))
                return parsed;
            return null;
        }

        private static string ReadString(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                return string.Empty;
            return value.ValueKind == JsonValueKind.String
                ? (value.GetString() ?? string.Empty)
                : value.ToString();
        }
    }
}
