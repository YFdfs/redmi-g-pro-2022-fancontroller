// UpdateCheck.cs —— 自动检查更新（只读 GitHub 的 releases/latest，不下载、不安装）。
// 联网失败、被墙、限流都只会静默返回 null，绝不影响主界面。
using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace FanUi.Services
{
    public static class UpdateCheck
    {
        public const string Repo = "YFdfs/redmi-g-pro-2022-fancontroller";
        public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";

        public static async Task<string> LatestTagAsync()
        {
            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("RedmiGPro2022FanController");
                    http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    string json = await http.GetStringAsync("https://api.github.com/repos/" + Repo + "/releases/latest");
                    using (var doc = JsonDocument.Parse(json))
                    {
                        JsonElement el;
                        if (doc.RootElement.TryGetProperty("tag_name", out el) && el.ValueKind == JsonValueKind.String)
                            return el.GetString();
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>tag 比当前版本新就返回 true（"v1.3" / "1.3" / "v1.3.1" 都认）。</summary>
        public static bool IsNewer(string tag, string current)
        {
            Version a, b;
            return Version.TryParse(Clean(tag), out a) && Version.TryParse(Clean(current), out b) && a > b;
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "0.0";
            s = s.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            return s;
        }
    }
}
