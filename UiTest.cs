#if UITEST
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinPub;

/// <summary>
/// Drives the app from the inside, as a gamepad would, and saves pictures of its own window.
/// Only in builds with -p:UiTest=true. WINPUB_KEYS is a list such as "Down,A,500,shot:item": buttons, pauses in ms, pictures.
/// </summary>
public partial class MainWindow
{
    async void RunUiTest()
    {
        foreach (var step in (Environment.GetEnvironmentVariable("WINPUB_KEYS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(step, out var pause)) await Task.Delay(pause);
            else if (step.StartsWith("shot:")) Shoot(step[5..]);
            else if (step.StartsWith("type:")) searchBox!.Text = step[5..];
            else if (step == "close") Close();
            else
            {
                var pad = Enum.Parse<Pad>(step.Replace("hold:", ""));
                OnPad(pad, test: true);
                if (step.StartsWith("hold:")) await Task.Delay(1200);
                OnPadReleased(pad);
            }
            await Task.Delay(120);
            App.Log($"ui {step}: {(Keyboard.FocusedElement as FrameworkElement)?.GetType().Name} {System.Windows.Automation.AutomationProperties.GetName(Keyboard.FocusedElement as DependencyObject ?? this)}{(Keyboard.FocusedElement as System.Windows.Controls.Button)?.Content as string}");
        }
    }

    void Shoot(string name)
    {
        var view = (FrameworkElement)Content;
        var picture = new DrawingVisual();
        using (var dc = picture.RenderOpen())
        {
            var all = new Rect(0, 0, view.ActualWidth * Zoom, view.ActualHeight * Zoom);
            dc.DrawRectangle(Background, null, all);
            dc.DrawRectangle(new VisualBrush(view) { Viewbox = all, ViewboxUnits = BrushMappingMode.Absolute }, null, all);
        }
        var bitmap = new RenderTargetBitmap((int)(view.ActualWidth * Zoom), (int)(view.ActualHeight * Zoom), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(picture);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        using var file = File.Create(App.DataFile($"{name}.png"));
        png.Save(file);
    }
}
#endif
