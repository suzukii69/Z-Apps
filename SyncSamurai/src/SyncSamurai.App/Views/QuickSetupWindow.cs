using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App.Views;

/// <summary>
/// "Run a quick configuration setup": offered the first time SyncSamurai starts (and any time from Preferences).
/// Windows startup choices, the first job, and Mobile &amp; Remote Devices. Nothing is ticked unless it is already on.
/// </summary>
public sealed class QuickSetupWindow : Window
{
    public const string DeviceOption = "Enable Mobile & Remote Devices Syncing and Backing up";

    private readonly MainViewModel _vm;
    private readonly ContentControl _page = new();
    private readonly Button _back = new() { Content = "Back", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _skipStep = new() { Content = "Skip this step", Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _next = new() { MinWidth = 130, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
    private readonly Button _skip = new() { MinWidth = 90, IsCancel = true };
    private readonly TextBlock _step = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };

    // Each option is Yes, No or Skip. Skip (the default) leaves things as they are.
    private readonly Choice _signIn = new("Start SyncSamurai when I sign in to Windows (in the tray)", "Turn on", "Turn off", "Skip");
    private readonly Choice _beforeSignIn = new("Start SyncSamurai with Windows, before anyone signs in", "Turn on", "Turn off", "Skip");
    private readonly Choice _tray = new("When I close the window", "Keep running in the tray", "Close completely", "Skip (ask me then)");
    private readonly Choice _devices = new(DeviceOption, "Enable", "Don't enable", "Skip");
    private int _index;

    private QuickSetupWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "SyncSamurai quick setup";
        Width = 640;
        Height = 640;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        _beforeSignIn.IsEnabled = ServiceSetup.Available;

        _step.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _next.SetResourceReference(StyleProperty, "PrimaryButton");
        _back.SetResourceReference(StyleProperty, "SoftButton");
        _skip.SetResourceReference(StyleProperty, "SoftButton");
        _skipStep.SetResourceReference(StyleProperty, "SoftButton");
        _skipStep.Click += (_, _) => SkipStep();
        _back.Click += (_, _) => Go(_index - 1);
        _next.Click += (_, _) => Next();
        _skip.Click += (_, _) => Close();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_back);
        buttons.Children.Add(_skipStep);
        buttons.Children.Add(_next);
        buttons.Children.Add(_skip);
        var bar = new DockPanel { Margin = new Thickness(24, 10, 24, 16) };
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(_step);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(new ScrollViewer { Content = _page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(24, 20, 24, 0) });
        Content = root;
        Go(0);
    }

    private static QuickSetupWindow? _open;

    /// <summary>Opens the guide (or brings the open one forward). <paramref name="closed"/> runs when it goes away.</summary>
    public static void Show(Window owner, MainViewModel vm, Action? closed = null)
    {
        if (_open is not null) { _open.Activate(); return; }
        // Not modal: the New Job and device windows it opens then work as they do from the main window.
        _open = new QuickSetupWindow(vm);
        if (owner.IsVisible) _open.Owner = owner;
        _open.Closed += (_, _) => { _open = null; closed?.Invoke(); };
        _open.Show();
    }

    private const int Review = 3, Done = 4;

    private void Go(int index)
    {
        _index = index;
        _page.Content = index switch { 1 => StartupPage(), 2 => DevicePage(), Review => ReviewPage(), Done => DonePage(), _ => WelcomePage() };
        bool step = index is >= 1 and <= 2;
        _step.Text = step ? $"Step {index} of 2" : "";
        _back.Visibility = step || index == Review ? Visibility.Visible : Visibility.Collapsed;
        _skipStep.Visibility = step ? Visibility.Visible : Visibility.Collapsed;
        _next.Content = index switch { 0 => "Run quick setup", Review => "Apply and finish", Done => "Finish", _ => "Next" };
        _skip.Content = index == 0 ? "Not now" : "Cancel setup";
        _skip.Visibility = index == Done ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Next()
    {
        if (_index == Review && !Apply()) return;
        if (_index == Done) { Close(); return; }
        Go(_index + 1);
    }

    private void SkipStep()
    {
        if (_index == 1) { _signIn.Skip(); _beforeSignIn.Skip(); _tray.Skip(); }
        if (_index == 2) _devices.Skip();
        Go(_index + 1);
    }

    private static StackPanel Page(string heading, string text)
    {
        var p = new StackPanel();
        p.Children.Add(new TextBlock { Text = heading, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        p.Children.Add(Text(text, 10));
        return p;
    }

    private static TextBlock Text(string text, double top = 6, double left = 0) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(left, top, 0, 0) };

    private static TextBlock Hint(string text, double left = 24)
    {
        var t = Text(text, 3, left);
        t.FontSize = 11;
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    /// <summary>A control that is kept between visits is taken out of the page it was on last.</summary>
    private static T Detached<T>(T element) where T : FrameworkElement
    {
        (element.Parent as Panel)?.Children.Remove(element);
        return element;
    }

    private StackPanel WelcomePage() => Page("Run a quick configuration setup?",
        "Two short steps:\n\n  1.  Choose how SyncSamurai starts with Windows\n  2.  Decide about Mobile & Remote Devices\n\n" +
        "Afterwards SyncSamurai offers to create your first Backup or Sync job. You can run this again later from Preferences → Quick setup guide.");

    private static string Now(bool on) => on ? "Now: on." : "Now: off.";

    private StackPanel StartupPage()
    {
        var p = Page("Windows startup", "Skip leaves an option as it is. Nothing changes until you press Apply at the end.");
        p.Children.Add(Detached(_signIn));
        p.Children.Add(Hint(Now(StartupRegistration.IsEnabled()), 0));
        p.Children.Add(Detached(_beforeSignIn));
        p.Children.Add(Hint(Now(ServiceSetup.IsInstalled()) + " No window can appear before sign-in, so this runs your automatic jobs and device backups " +
                            "in the background. Windows asks for administrator approval and your account password.", 0));
        p.Children.Add(Detached(_tray));
        p.Children.Add(Hint("If you choose here, SyncSamurai does not ask again when you close the window. You can change it in Settings → Windows Startup.", 0));
        return p;
    }

    private StackPanel DevicePage()
    {
        var p = Page("Mobile & Remote Devices", "Phones, tablets and other computers on your network can back up to this PC and sync with it. " +
                                                "Each one runs a small SyncSamurai agent.");
        p.Children.Add(Detached(_devices));
        p.Children.Add(Hint("Windows may ask whether SyncSamurai may use the network: allow it on private networks.", 0));
        p.Children.Add(Hint(Now(_vm.DeviceBackupsEnabled), 0));
        var agents = AgentList();
        void Show() => agents.Visibility = _devices.Value == true ? Visibility.Visible : Visibility.Collapsed;
        _devices.Changed = Show;
        Show();
        p.Children.Add(agents);
        return p;
    }

    private static string AgentsFolder => Path.Combine(AppContext.BaseDirectory, DevicesWindow.AgentsFolderName);

    /// <summary>The agent for each system, with where its file is.</summary>
    private static StackPanel AgentList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        list.Children.Add(new TextBlock { Text = "Available agents", FontWeight = FontWeights.SemiBold });
        list.Children.Add(new TextBox
        {
            Text = AgentsFolder, IsReadOnly = true, Margin = new Thickness(0, 4, 0, 2), TextWrapping = TextWrapping.Wrap,
        });
        foreach (var (folder, device) in new[]
        {
            ("Windows", "Windows PCs"), ("macOS", "Macs"), ("Linux", "Linux computers"), ("Android", "Android phones and tablets"),
            ("iOS", "iPhone and iPad (source code only: needs a Mac and Xcode to build)"),
        })
        {
            string dir = Path.Combine(AgentsFolder, folder);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToList() : new();
            list.Children.Add(new TextBlock { Text = $"{device}  —  folder \"{folder}\"", Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
            list.Children.Add(Hint(files.Count > 0 ? string.Join("\n", files.Take(4))
                : Directory.Exists(dir) ? "see the files in that folder" : "not included with this copy (it comes with the SyncSamurai installer)", 12));
        }
        var open = new Button { Content = "Open the agents folder", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 8), IsEnabled = Directory.Exists(AgentsFolder) };
        open.SetResourceReference(StyleProperty, "SoftButton");
        open.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AgentsFolder}\"") { UseShellExecute = true });
        list.Children.Add(open);
        return list;
    }

    private StackPanel ReviewPage()
    {
        static string Say(Choice c) => c.Value switch { true => c.YesText, false => c.NoText, _ => "Skipped, left as it is" };
        var p = Page("Check your choices", "Go Back to change anything. Press Apply to make these changes.");
        foreach (var c in new[] { _signIn, _beforeSignIn, _tray, _devices })
        {
            p.Children.Add(new TextBlock { Text = c.Title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) });
            var answer = Text(Say(c), 2);
            answer.FontWeight = FontWeights.SemiBold;
            p.Children.Add(answer);
        }
        return p;
    }

    private bool Apply()
    {
        // The service first: it is the one that can be cancelled, and then nothing else has changed yet.
        if (_beforeSignIn.Value is bool want && ServiceSetup.Available && want != ServiceSetup.IsInstalled())
        {
            bool changed = want ? ServiceSetup.Install(this, _vm.Paths) : ServiceSetup.Remove(this);
            if (!changed) return false; // stay here: Back to skip it, or Apply to try again
        }
        if (_signIn.Value is not null || _tray.Value is not null) _vm.ApplyStartup(_signIn.Value, _tray.Value);
        if (_devices.Value is bool on && on != _vm.DeviceBackupsEnabled) _vm.SetDeviceBackups(on);
        return true;
    }

    private StackPanel DonePage()
    {
        var p = Page("All set",
            $"{Tick(StartupRegistration.IsEnabled())}  Start when you sign in\n" +
            $"{Tick(ServiceSetup.IsInstalled())}  Start before anyone signs in\n" +
            $"{Tick(_vm.Settings.CloseToTray)}  Closing the window keeps SyncSamurai in the tray\n" +
            $"{Tick(_vm.DeviceBackupsEnabled)}  Mobile & Remote Devices");
        if (_vm.DeviceBackupsEnabled)
        {
            p.Children.Add(Text($"Next for devices: install the agent from\n{AgentsFolder}\non each device, then pair it.", 14));
            var pair = new Button { Content = "Pair a device now…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            pair.SetResourceReference(StyleProperty, "SoftButton");
            pair.Click += (_, _) => { _vm.DevicesCommand.Execute(null); Activate(); };
            p.Children.Add(pair);
        }
        return p;
    }

    /// <summary>One option of the guide: a title and three pills, with Skip selected until the user picks.</summary>
    private sealed class Choice : StackPanel
    {
        private readonly RadioButton _yes, _no, _skip;
        public string Title { get; }
        public string YesText { get; }
        public string NoText { get; }
        public Action? Changed { get; set; }

        public Choice(string title, string yes, string no, string skip)
        {
            Title = title;
            YesText = yes;
            NoText = no;
            Margin = new Thickness(0, 16, 0, 0);
            Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var row = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            RadioButton Add(string text)
            {
                var b = new RadioButton { Content = text, Margin = new Thickness(0, 4, 8, 0) };
                b.SetResourceReference(StyleProperty, "FilterPill");
                AutomationProperties.SetName(b, $"{title}: {text}");
                b.Checked += (_, _) => Changed?.Invoke();
                row.Children.Add(b);
                return b;
            }
            _yes = Add(yes);
            _no = Add(no);
            _skip = Add(skip);
            _skip.IsChecked = true;
            Children.Add(row);
        }

        public bool? Value => _yes.IsChecked == true ? true : _no.IsChecked == true ? false : null;
        public void Skip() => _skip.IsChecked = true;
    }

    private static string Tick(bool on) => on ? "✔" : "—";
}
