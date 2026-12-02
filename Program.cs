using System;
using System.Windows.Forms;

namespace GuyanwuMic
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            // 必须在创建任何窗口前设置: 让程序按每个显示器的 DPI 缩放(4K 高缩放下不再显示过小)
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
