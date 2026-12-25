using System;
using System.IO;

namespace RevitAddin
{
    /// <summary>请求/结果/日志路径配置：优先 MARVIS_* 环境变量（避开系统级同名旧插件的 REVITJSON_* 冲突），其次 REVITJSON_*，最后默认目录</summary>
    internal static class Config
    {
        public const string DefaultDir = @"C:\Users\gyy18\Documents\Marvis\ai-modeling";

        /// <summary>先读 MARVIS_*，再读 REVITJSON_*；两者都空则返回 null</summary>
        private static string Env(string primary, string legacy)
        {
            string v = Environment.GetEnvironmentVariable(primary);
            if (!string.IsNullOrEmpty(v)) return v;
            v = Environment.GetEnvironmentVariable(legacy);
            if (!string.IsNullOrEmpty(v)) return v;
            return null;
        }

        public static string RequestPath
        {
            get
            {
                string p = Env("MARVIS_REQUEST", null);
                if (!string.IsNullOrEmpty(p)) return p;
                return Path.Combine(DefaultDir, "revit-request.json");
            }
        }

        public static string ResultPath
        {
            get
            {
                string p = Env("MARVIS_RESULT", null);
                if (!string.IsNullOrEmpty(p)) return p;
                return Path.Combine(DefaultDir, "revit-result.json");
            }
        }

        public static string SavePath
        {
            get { return Env("MARVIS_SAVE", null); }
        }

        public static bool QuitWhenDone
        {
            get
            {
                string v = Env("MARVIS_QUIT", "REVITJSON_QUIT");
                if (string.IsNullOrEmpty(v)) return true;
                return !v.Equals("0") && !v.Equals("false", StringComparison.OrdinalIgnoreCase);
            }
        }

        public static string LogPath
        {
            get
            {
                string p = Env("MARVIS_LOG", "REVITJSON_LOG");
                if (!string.IsNullOrEmpty(p)) return p;
                return @"D:\Revit 2022\revit-json-plugin.log";
            }
        }

        public static void Log(string msg)
        {
            try
            {
                File.AppendAllText(LogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [V4] " + msg + Environment.NewLine,
                    new System.Text.UTF8Encoding(false));
            }
            catch { }
        }
    }
}
