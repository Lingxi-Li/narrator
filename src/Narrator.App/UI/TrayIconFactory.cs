using System.Drawing.Drawing2D;
using Narrator.App.Hotkey;

namespace Narrator.App.UI;

public static class TrayIconFactory
{
    internal static readonly Color DefaultBackgroundColor = Color.FromArgb(0, 120, 212);
    internal static readonly Color SpeakingBackgroundColor = Color.FromArgb(22, 163, 74);
    internal static readonly Color CheckingBackgroundColor = Color.FromArgb(217, 119, 6);
    internal static readonly Color ErrorBackgroundColor = Color.FromArgb(220, 38, 38);

    public static Icon CreateDefaultIcon() => CreateIcon(DefaultBackgroundColor);

    public static Icon CreateSpeakingIcon() => CreateIcon(SpeakingBackgroundColor);

    public static Icon CreateCheckingIcon() => CreateIcon(CheckingBackgroundColor);

    public static Icon CreateErrorIcon() => CreateIcon(ErrorBackgroundColor);

    private static Icon CreateIcon(Color backgroundColor)
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(backgroundColor);
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            // Draw minimalist speaker cone + sound waves in white.
            using var fgBrush = new SolidBrush(Color.White);
            PointF[] speaker =
            [
                new PointF(8f, 13f),
                new PointF(12f, 13f),
                new PointF(17f, 8.5f),
                new PointF(17f, 23.5f),
                new PointF(12f, 19f),
                new PointF(8f, 19f),
            ];
            g.FillPolygon(fgBrush, speaker);

            using var wavePen = new Pen(Color.White, 2.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawArc(wavePen, 16f, 11f, 6f, 10f, -50f, 100f);
            g.DrawArc(wavePen, 18.5f, 8f, 8.5f, 16f, -50f, 100f);
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }
}
