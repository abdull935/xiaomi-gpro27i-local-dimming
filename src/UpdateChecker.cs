using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;

namespace XiaomiDimming
{
    public sealed class UpdateCheckResult
    {
        public readonly bool Success;
        public readonly bool UpdateAvailable;
        public readonly string CurrentVersionText;
        public readonly string LatestVersionText;
        public readonly string ReleaseUrl;
        public readonly string ErrorMessage;

        public UpdateCheckResult(
            bool success,
            bool updateAvailable,
            string currentVersionText,
            string latestVersionText,
            string releaseUrl,
            string errorMessage)
        {
            Success = success;
            UpdateAvailable = updateAvailable;
            CurrentVersionText = currentVersionText ?? "";
            LatestVersionText = latestVersionText ?? "";
            ReleaseUrl = UpdateChecker.ResolveSafeReleaseUrl(releaseUrl);
            ErrorMessage = errorMessage ?? "";
        }
    }

    /// <summary>
    /// Isolated, strictly manual GitHub Releases update checker (zero background/startup requests,
    /// zero auto-downloads, hard URL allowlist pinned to the official GitHub repository).
    /// </summary>
    public static class UpdateChecker
    {
        public const string RepoOwner = "abdull935";
        public const string RepoName = "xiaomi-gpro27i-local-dimming";
        public const string ApiLatestReleaseUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        public const string OfficialReleasesUrl = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/latest";
        public const string OfficialReleaseTagPrefix = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/tag/";

        private const int RequestTimeoutMs = 8000;
        private const int MaxResponseBytes = 262144;

        public static Version GetCurrentAppVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) return NormalizeVersion(v);
            }
            catch { }
            return new Version(1, 3, 2, 0);
        }

        public static Version NormalizeVersion(Version v)
        {
            if (v == null) return new Version(0, 0, 0, 0);
            int major = v.Major < 0 ? 0 : v.Major;
            int minor = v.Minor < 0 ? 0 : v.Minor;
            int build = v.Build < 0 ? 0 : v.Build;
            int rev   = v.Revision < 0 ? 0 : v.Revision;
            return new Version(major, minor, build, rev);
        }

        public static string FormatVersion(Version v)
        {
            Version n = NormalizeVersion(v);
            if (n.Revision > 0)
                return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.{3}", n.Major, n.Minor, n.Build, n.Revision);
            return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", n.Major, n.Minor, n.Build);
        }

        /// <summary>
        /// Parses a semantic/GitHub tag version (e.g. "v1.3.2", "1.3.10", "v1.3.2-rc1") into a
        /// normalized 4-part System.Version without throwing. Ignores pre-release/build suffixes.
        /// </summary>
        public static bool TryParseSemanticVersion(string rawTag, out Version version)
        {
            version = null;
            if (string.IsNullOrEmpty(rawTag)) return false;

            string s = rawTag.Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
                s = s.Substring(1);

            int suffixIdx = s.IndexOfAny(new char[] { '-', '+' });
            if (suffixIdx >= 0)
                s = s.Substring(0, suffixIdx);

            s = s.Trim();
            if (string.IsNullOrEmpty(s)) return false;

            string[] parts = s.Split('.');
            if (parts.Length < 2 || parts.Length > 4) return false;

            int[] nums = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (string.IsNullOrEmpty(part) || part.Length > 9) return false;
                for (int j = 0; j < part.Length; j++)
                {
                    char c = part[j];
                    if (c < '0' || c > '9') return false;
                }
                int val;
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out val) || val < 0)
                    return false;
                nums[i] = val;
            }

            version = new Version(nums[0], nums[1], nums[2], nums[3]);
            return true;
        }

        public static bool IsNewerVersion(Version latest, Version current)
        {
            if (latest == null || current == null) return false;
            return NormalizeVersion(latest) > NormalizeVersion(current);
        }

        /// <summary>
        /// Enforces the hard URL allowlist: only permits official GitHub release tag URLs for this
        /// repository with safe characters, otherwise falls back to OfficialReleasesUrl.
        /// </summary>
        public static string ResolveSafeReleaseUrl(string candidateUrl)
        {
            if (string.IsNullOrEmpty(candidateUrl))
                return OfficialReleasesUrl;

            if (!candidateUrl.StartsWith(OfficialReleaseTagPrefix, StringComparison.Ordinal))
                return OfficialReleasesUrl;

            string suffix = candidateUrl.Substring(OfficialReleaseTagPrefix.Length);
            if (string.IsNullOrEmpty(suffix) || suffix.Length > 128)
                return OfficialReleasesUrl;

            if (suffix.IndexOf("..", StringComparison.Ordinal) >= 0)
                return OfficialReleasesUrl;

            for (int i = 0; i < suffix.Length; i++)
            {
                char c = suffix[i];
                if (c <= 0x20 || c >= 0x7F)
                    return OfficialReleasesUrl;
                if (c == '?' || c == '#' || c == '\\' || c == '"' || c == '\'' || c == '<' || c == '>' || c == '/')
                    return OfficialReleasesUrl;
            }

            return candidateUrl;
        }

        public static void OpenReleasePage(string candidateUrl)
        {
            string safeUrl = ResolveSafeReleaseUrl(candidateUrl);
            try
            {
                var psi = new ProcessStartInfo(safeUrl);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch { }
        }

        /// <summary>
        /// Extracts a top-level JSON string field from a JSON object without external libraries.
        /// Tracks nesting depth so matching keys inside nested objects or release body strings are ignored.
        /// </summary>
        public static string ExtractJsonStringField(string json, string fieldName)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(fieldName))
                return null;

            int len = json.Length;
            int i = 0;
            int depth = 0;

            while (i < len)
            {
                char c = json[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    i++;
                    continue;
                }

                if (c == '{' || c == '[')
                {
                    depth++;
                    i++;
                    continue;
                }

                if (c == '}' || c == ']')
                {
                    if (depth > 0) depth--;
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    string token;
                    if (!TryReadJsonString(json, ref i, out token))
                        return null;

                    if (depth == 1)
                    {
                        int k = i;
                        while (k < len && (json[k] == ' ' || json[k] == '\t' || json[k] == '\r' || json[k] == '\n'))
                            k++;

                        if (k < len && json[k] == ':')
                        {
                            k++;
                            while (k < len && (json[k] == ' ' || json[k] == '\t' || json[k] == '\r' || json[k] == '\n'))
                                k++;

                            if (string.Equals(token, fieldName, StringComparison.Ordinal))
                            {
                                if (k < len && json[k] == '"')
                                {
                                    string val;
                                    if (TryReadJsonString(json, ref k, out val))
                                        return val;
                                }
                                return null;
                            }
                            i = k;
                            continue;
                        }
                    }
                    continue;
                }

                i++;
            }

            return null;
        }

        private static bool TryReadJsonString(string json, ref int index, out string value)
        {
            value = null;
            int len = json.Length;
            if (index >= len || json[index] != '"') return false;
            index++;

            var sb = new StringBuilder();
            while (index < len)
            {
                char c = json[index++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (index >= len) return false;
                    char esc = json[index++];
                    if (esc == '"') sb.Append('"');
                    else if (esc == '\\') sb.Append('\\');
                    else if (esc == '/') sb.Append('/');
                    else if (esc == 'b') sb.Append('\b');
                    else if (esc == 'f') sb.Append('\f');
                    else if (esc == 'n') sb.Append('\n');
                    else if (esc == 'r') sb.Append('\r');
                    else if (esc == 't') sb.Append('\t');
                    else if (esc == 'u')
                    {
                        if (index + 4 > len) return false;
                        int code;
                        if (!int.TryParse(json.Substring(index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            return false;
                        sb.Append((char)code);
                        index += 4;
                    }
                    else
                    {
                        sb.Append(esc);
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return false;
        }

        /// <summary>
        /// Pure offline evaluation of a GitHub Releases API JSON payload against currentVersion.
        /// </summary>
        public static UpdateCheckResult ParseLatestReleaseResponse(string json, Version currentVersion)
        {
            Version cur = NormalizeVersion(currentVersion);
            string curText = FormatVersion(cur);

            string tagName = ExtractJsonStringField(json, "tag_name");
            Version latest;
            if (!TryParseSemanticVersion(tagName, out latest))
            {
                return new UpdateCheckResult(
                    false, false, curText, "", OfficialReleasesUrl,
                    "Could not parse latest release version from GitHub response.");
            }

            string htmlUrl = ExtractJsonStringField(json, "html_url");
            string safeUrl = ResolveSafeReleaseUrl(htmlUrl);
            bool newer = IsNewerVersion(latest, cur);
            return new UpdateCheckResult(true, newer, curText, FormatVersion(latest), safeUrl, "");
        }

        /// <summary>
        /// Performs a single on-demand HTTPS GET against GitHub's latest release API (8 s timeout).
        /// Never called automatically; only invoked when the user clicks "Check for Updates...".
        /// </summary>
        public static UpdateCheckResult CheckLatestRelease(Version currentVersion)
        {
            Version cur = NormalizeVersion(currentVersion);
            string curText = FormatVersion(cur);
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

                var req = (HttpWebRequest)WebRequest.Create(ApiLatestReleaseUrl);
                req.Method = "GET";
                req.UserAgent = "XiaomiDimming/" + curText;
                req.Accept = "application/vnd.github+json";
                req.Timeout = RequestTimeoutMs;
                req.ReadWriteTimeout = RequestTimeoutMs;
                req.AllowAutoRedirect = true;
                req.MaximumAutomaticRedirections = 3;

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        return new UpdateCheckResult(
                            false, false, curText, "", OfficialReleasesUrl,
                            "GitHub returned HTTP " + (int)resp.StatusCode + ".");
                    }

                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream == null)
                        {
                            return new UpdateCheckResult(
                                false, false, curText, "", OfficialReleasesUrl,
                                "Empty response from GitHub.");
                        }

                        byte[] buf = new byte[4096];
                        using (var ms = new MemoryStream())
                        {
                            int total = 0;
                            int read;
                            while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                            {
                                int take = Math.Min(read, MaxResponseBytes - total);
                                if (take > 0)
                                {
                                    ms.Write(buf, 0, take);
                                    total += take;
                                }
                                if (total >= MaxResponseBytes) break;
                            }
                            string json = Encoding.UTF8.GetString(ms.ToArray());
                            return ParseLatestReleaseResponse(json, cur);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(false, false, curText, "", OfficialReleasesUrl, ex.Message);
            }
        }
    }
}
