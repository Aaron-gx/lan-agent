using System;
using System.Drawing;
using System.Drawing.Imaging;
class ShotTest {
    static void Main() {
        try {
            Rectangle b = System.Windows.Forms.SystemInformation.VirtualScreen;
            using (Bitmap bmp = new Bitmap(b.Width, b.Height))
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size);
                bmp.Save("shot.png", ImageFormat.Png);
                Console.WriteLine("[OK] 截图成功: " + b.Width + "x" + b.Height);
            }
        } catch (Exception ex) { Console.WriteLine("[FAIL] " + ex.Message); }
    }
}
