using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitAddin
{
    public class AutoRunner : IExternalApplication
    {
        private static Document _pendingDoc;
        private static int _idleHits;
        private static bool _running;
        private static bool _started;

        public Result OnStartup(UIControlledApplication application)
        {
            Log("STARTUP pid=" + Process.GetCurrentProcess().Id + " request=" + Config.RequestPath);
            application.ControlledApplication.DocumentOpened += OnDocumentOpened;
            application.Idling += OnIdling;
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            Log("SHUTDOWN");
            return Result.Succeeded;
        }

        private static void Log(string m)
        {
            try { File.AppendAllText(@"C:\Users\gyy18\AppData\Local\Temp\opencode\autolog.txt",
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + m + "\r\n"); } catch { }
        }

        private void OnDocumentOpened(object sender, Autodesk.Revit.DB.Events.DocumentOpenedEventArgs e)
        {
            try
            {
                string path = "";
                try { path = e.Document != null ? e.Document.PathName : ""; } catch { }
                Log("DocumentOpened: " + path + " reqExists=" + File.Exists(Config.RequestPath));
                if (!File.Exists(Config.RequestPath))
                {
                    Log("无请求文件，跳过");
                    return;
                }
                if (e.Document == null) return;
                if (e.Document.IsFamilyDocument) { Log("族文档，跳过"); return; }
                _pendingDoc = e.Document;
                _idleHits = 0;
                Log("检测到请求，等待 Idling");
            }
            catch (Exception ex) { Log("DocumentOpened 异常: " + ex.Message); }
        }

        private void OnIdling(object sender, Autodesk.Revit.UI.Events.IdlingEventArgs e)
        {
            CheckQuitFallback();
            if (_pendingDoc == null || _running) return;
            _idleHits++;
            Log("Idling hit=" + _idleHits);
            if (_idleHits < 2) return;
            _running = true;
            var doc = _pendingDoc;
            _pendingDoc = null;
            try
            {
                Log("开始 RunAndFinish");
                RevitRunner.RunAndFinish(doc, true);
                Log("RunAndFinish 完成");
            }
            catch (Exception ex)
            {
                Log("自动执行失败: " + ex);
                TryWriteError(ex);
            }
            finally { _running = false; }
        }

        private static void TryWriteError(Exception ex)
        {
            try
            {
                var r = new System.Collections.Generic.Dictionary<string, object>();
                r["status"] = "error";
                r["message"] = ex.Message;
                r["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                File.WriteAllText(Config.ResultPath, Json.Serialize(r), new UTF8Encoding(false));
            }
            catch { }
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_SYSCOMMAND = 0x0112;
        private const int SC_CLOSE = 0xF060;
        private static System.DateTime _quitAt = System.DateTime.MinValue;

        public static void RequestQuit()
        {
            try
            {
                Process p = Process.GetCurrentProcess();
                IntPtr h = p.MainWindowHandle;
                Log("请求退出 hwnd=" + h);
                if (h != IntPtr.Zero) PostMessage(h, WM_SYSCOMMAND, (IntPtr)SC_CLOSE, IntPtr.Zero);
                _quitAt = System.DateTime.Now;
            }
            catch (Exception ex) { Log("退出异常: " + ex.Message); }
        }

        public static void CheckQuitFallback()
        {
            if (_quitAt == System.DateTime.MinValue) return;
            if ((System.DateTime.Now - _quitAt).TotalSeconds < 20) return;
            try
            {
                Log("SC_CLOSE 未生效，强制结束");
                Process.GetCurrentProcess().Kill();
            }
            catch { }
        }
    }
}
