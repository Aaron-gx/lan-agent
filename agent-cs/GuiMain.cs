// ============================================================================
//  GuiMain.cs —— GUI 程序入口（与 Agent.cs / Client.cs 分开编译）
// ============================================================================

using System;
using System.Windows.Forms;

namespace LanAgent
{
    public static class GuiMain
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new GuiForm());
        }
    }
}
