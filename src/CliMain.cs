using System;
using System.Runtime.InteropServices;

namespace XiaomiDimming
{
    internal static class CliMain
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        private static int Main(string[] args)
        {
            try
            {
                var settings = AppSettings.Load();
                return CliRunner.Run(
                    args,
                    settings,
                    null,
                    Console.Out,
                    Console.Error,
                    delegate()
                    {
                        try
                        {
                            uint msg = RegisterWindowMessage("XiaomiGPro27i_RefreshTray_v3");
                            if (msg != 0) PostMessage(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
                        }
                        catch { }
                    });
            }
            finally
            {
                XiaomiMonitorController.Shutdown();
            }
        }
    }
}
