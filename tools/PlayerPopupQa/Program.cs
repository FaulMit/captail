using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Captail;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] { "Languages/Strings.en.xaml", "Themes/Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Captail;component/{resource}")
            });
        var clip = new ReplayClip("missing-popup-qa.mp4", "Popup QA", null,
            DateTime.Now, 0, TimeSpan.FromSeconds(10), null);
        var player = new ClipEditorWindow(new ReplayLibrary(new FfmpegAdapter()),
            AppContext.BaseDirectory, clip, _ => { }, ClipWindowMode.Preview);
        var other = new Window { Title = "Popup QA focus target", Width = 300, Height = 200 };
        int failures = 0;
        player.ContentRendered += async (_, _) =>
        {
            try
            {
                foreach (var (buttonName, popupName) in new[] {
                    ("OutputSettingsButton", "OutputSettingsPopup"),
                    ("PlayerHelpButton", "PlayerHelpPopup") })
                {
                    player.Activate();
                    await Task.Delay(100);
                    var popup = (Popup)player.FindName(popupName);
                    ((Button)player.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!player.IsActive || !popup.IsOpen)
                        throw new InvalidOperationException("Player must be active with popup open before switching.");
                    if (popupName == "OutputSettingsPopup")
                    {
                        var combo = (ComboBox)player.FindName("VideoCodecComboBox");
                        combo.Focus();
                        combo.IsDropDownOpen = true;
                        await Task.Delay(100);
                        if (!popup.IsOpen || !combo.IsDropDownOpen)
                            throw new InvalidOperationException("Settings must stay open during combo-box interaction.");
                        combo.IsDropDownOpen = false;
                    }
                    other.Show();
                    other.Activate();
                    await Task.Delay(150);
                    if (player.IsActive || !other.IsActive)
                        throw new InvalidOperationException("Focus did not leave player.");
                    bool passed = !popup.IsOpen;
                    Console.WriteLine($"{popupName} DEACTIVATE {(passed ? "PASS" : "FAIL")}: open={popup.IsOpen}");
                    if (!passed) failures++;
                    popup.IsOpen = false;
                    player.Activate();
                    await Task.Delay(100);
                    if (popup.IsOpen) throw new InvalidOperationException("Popup reopened on activation.");
                    ((Button)player.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!popup.IsOpen) throw new InvalidOperationException("Popup did not reopen by button.");
                    ((Button)player.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (popup.IsOpen) throw new InvalidOperationException("Button did not close popup.");
                }
            }
            catch (Exception exception) { Console.WriteLine(exception); failures++; }
            finally { other.Close(); player.Close(); app.Shutdown(); }
        };
        app.Run(player);
        return failures == 0 ? 0 : 1;
    }
}
