using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace frontend;

internal static class InstallerTheme
{
    private static readonly Dictionary<string, Color> Colors = ReadPalette();

    private static Dictionary<string, Color> ReadPalette()
    {
        using var resource = typeof(InstallerTheme).Assembly.GetManifestResourceStream("BigBrother.Installer.Theme")!;
        var root = XElement.Load(resource);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return root.Elements(root.Name.Namespace + "SolidColorBrush")
            .Where(element => element.Attribute("Color")?.Value.Length == 7)
            .ToDictionary(element => element.Attribute(x + "Key")!.Value,
                element => ColorTranslator.FromHtml(element.Attribute("Color")!.Value));
    }

    internal static Color Brush(string name) => Colors[name];

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    internal static void Apply(Form window)
    {
        window.BackColor = Brush("WindowBackground");
        window.ForeColor = Brush("TitleBarText");
        window.Font = new Font("Segoe UI", 10);
        window.AutoScaleDimensions = new SizeF(96, 96);
        window.AutoScaleMode = AutoScaleMode.Dpi;
        window.HandleCreated += (_, _) =>
        {
            int dark = 1;
            if (DwmSetWindowAttribute(window.Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(window.Handle, 19, ref dark, sizeof(int));
        };
    }

    internal static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button {
            Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            Font = new Font("Segoe UI Semibold", 10),
            BackColor = Brush(primary ? "Accent" : "SurfaceAlt"),
            ForeColor = Brush(primary ? "OnAccent" : "TitleBarText")
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Brush(primary ? "AccentHover" : "SurfaceAltHover");
        button.FlatAppearance.MouseDownBackColor = Brush(primary ? "AccentPressed" : "SurfaceAltPressed");
        return button;
    }
}
