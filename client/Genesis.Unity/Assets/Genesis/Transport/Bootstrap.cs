using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Genesis.Contracts;

namespace Genesis.Transport
{
    public static class Bootstrap
    {
        private const int FileLimit = 4 * 1024 * 1024;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        public static async Task<JoinTicket> JoinAsync(string baseUrl, string cacheDirectory, Func<string, Type, object> deserialize,
            string resumeToken = null, bool spectator = false, int seed = 0, string preset = "standard",
            CancellationToken cancellation = default)
        {
            if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var endpoint)
                || (endpoint.Scheme != "http" && endpoint.Scheme != "https"))
                throw new InvalidOperationException("Укажите HTTP-адрес сервера");

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["resumeToken"] = resumeToken ?? "",
                ["spectator"] = spectator ? "true" : "false",
                ["seed"] = seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["preset"] = preset
            });
            using var response = await Http.PostAsync(new Uri(endpoint, "api/v1/dev/session"), form, cancellation).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadAsync(response, 4096, cancellation).ConfigureAwait(false);
                throw new InvalidOperationException(Encoding.UTF8.GetString(error));
            }

            var data = await ReadAsync(response, 4096, cancellation).ConfigureAwait(false);
            var ticket = (JoinTicket)deserialize(Encoding.UTF8.GetString(data), typeof(JoinTicket));
            if (ticket == null || !IsHash(ticket.contentHash) || string.IsNullOrEmpty(ticket.ticket)
                || string.IsNullOrEmpty(ticket.matchId) || string.IsNullOrEmpty(ticket.sessionId))
                throw new InvalidDataException("Сервер вернул неполный билет матча");

            await PrepareContentAsync(endpoint, cacheDirectory, ticket.contentHash, deserialize, cancellation).ConfigureAwait(false);
            return ticket;
        }

        public static async Task PrepareContentAsync(Uri endpoint, string cacheDirectory, string hash,
            Func<string, Type, object> deserialize, CancellationToken cancellation = default)
        {
            if (!IsHash(hash))
                throw new InvalidDataException("Некорректный хэш манифеста");

            byte[] raw = await GetAsync(new Uri(endpoint, "api/v1/content/manifests/" + hash), 65536, cancellation).ConfigureAwait(false);
            if (Hash(raw) != hash)
                throw new InvalidDataException("Манифест не соответствует версии матча");

            var manifest = (Manifest)deserialize(Encoding.UTF8.GetString(raw), typeof(Manifest));
            if (manifest == null || manifest.schemaVersion != 1 || manifest.protocolMajor != Protocol.Major
                || manifest.dependencies?.Length > 0 || !Version.TryParse(manifest.minClientVersion, out var minimum)
                || minimum > new Version(Protocol.Version) || manifest.files == null || manifest.files.Length < 1 || manifest.files.Length > 32)
                throw new InvalidDataException("Набор данных несовместим с клиентом");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var file in manifest.files)
            {
                if (file == null || !IsSafePath(file.path) || !IsHash(file.sha256) || !paths.Add(file.path)
                    || file.size < 1 || file.size > FileLimit || (total += file.size) > 2 * FileLimit)
                    throw new InvalidDataException("Некорректный файл набора данных");
            }

            Directory.CreateDirectory(cacheDirectory);
            var destination = Path.Combine(cacheDirectory, hash);
            if (ValidCache(destination, manifest))
                return;

            var staging = Path.Combine(cacheDirectory, ".incoming-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                foreach (var file in manifest.files)
                {
                    byte[] bytes = await GetAsync(new Uri(endpoint, "api/v1/content/blobs/" + file.sha256), file.size, cancellation)
                        .ConfigureAwait(false);
                    if (bytes.Length != file.size || Hash(bytes) != file.sha256)
                        throw new InvalidDataException("Набор данных не прошёл проверку целостности");

                    var path = Path.Combine(staging, file.path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(path, bytes);
                }
                File.WriteAllBytes(Path.Combine(staging, "manifest.json"), raw);

                if (Directory.Exists(destination) && !ValidCache(destination, manifest))
                    Directory.Move(destination, Path.Combine(cacheDirectory, ".invalid-" + Guid.NewGuid().ToString("N")));
                if (!Directory.Exists(destination))
                {
                    try { Directory.Move(staging, destination); }
                    catch (IOException) when (ValidCache(destination, manifest)) { }
                }
                if (!ValidCache(destination, manifest))
                    throw new InvalidDataException("Не удалось активировать проверенный набор данных");
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }
        }

        private static bool ValidCache(string path, Manifest manifest)
        {
            return manifest.files.All(file =>
            {
                var candidate = Path.Combine(path, file.path);
                var info = new FileInfo(candidate);
                return info.Exists && info.Length == file.size && Hash(File.ReadAllBytes(candidate)) == file.sha256;
            });
        }

        private static bool IsSafePath(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 180 || value == "manifest.json")
                return false;
            return value.Split('/').All(part => part.Length > 0 && part != "." && part != ".."
                && part.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c is '-' or '_' or '.'));
        }

        private static bool IsHash(string value) => value?.Length == 64 && value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');

        private static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static async Task<byte[]> GetAsync(Uri url, int limit, CancellationToken cancellation)
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await ReadAsync(response, limit, cancellation).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, CancellationToken cancellation)
        {
            if (response.Content.Headers.ContentLength > limit)
                throw new InvalidDataException("Ответ сервера больше допустимого размера");

            using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > limit)
                    throw new InvalidDataException("Ответ сервера больше допустимого размера");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
    }
}
