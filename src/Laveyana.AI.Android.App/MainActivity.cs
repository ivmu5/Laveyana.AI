using System.Security.Cryptography;
using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using global::Android.Text;
using global::Android.Views;
using global::Android.Widget;

namespace Laveyana.AI.Android.App;

[Activity(Name = "com.laveyana.ai.MainActivity", Label = "Laveyana AI Host", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask)]
public sealed class MainActivity : Activity
{
    private TextView _status = null!;
    private TextView _signer = null!;
    private EditText _grants = null!;
    private CheckBox _fixture = null!;
    private CheckBox _files = null!;
    private CheckBox _fixtureTools = null!;
    private Button _start = null!;
    private Button _stop = null!;
    private Button _save = null!;
    private Button _diagnostic = null!;
    private string? _hostPin;
    private bool _configurationReadable;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var padding = (int)(16 * (Resources?.DisplayMetrics?.Density ?? 1));
        root.SetPadding(padding, padding, padding, padding);
        var scroll = new ScrollView(this);
        scroll.AddView(root);
        SetContentView(scroll);

        _status = Label(root, "Service stopped.", 20);
        _signer = Label(root, "Host SHA-256 signing certificate", 14);
        AddButton(root, "Copy host fingerprint", (_, _) => CopyHostPin());
        Label(root, "Authorized applications", 18);
        Label(root, "Enter one exact package=SHA256 certificate fingerprint per line. Only apps with the host's signature permission and a matching grant can connect. Remove lines to revoke access, then save while stopped.", 14);
        _grants = new EditText(this)
        {
            Hint = "com.laveyana.ai.diagnostic=…",
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagNoSuggestions,
            Gravity = GravityFlags.Top
        };
        _grants.SetMinLines(4);
        _grants.SetMaxLines(10);
        root.AddView(_grants);
        _diagnostic = AddButton(root, "Add same-signed diagnostic client", (_, _) => AddDiagnosticClient());
        _fixture = new CheckBox(this) { Text = "Enable local diagnostic fixture (no network)" };
        root.AddView(_fixture);
        _files = new CheckBox(this) { Text = "Allow all listed clients to upload and download their own service files" };
        root.AddView(_files);
        _fixtureTools = new CheckBox(this) { Text = "Allow only the diagnostic app to request the fixture tool (no execution)" };
        root.AddView(_fixtureTools);
        _fixture.CheckedChange += (_, _) => { if (!_fixture.Checked) _fixtureTools.Checked = false; Refresh(); };
        _save = AddButton(root, "Save configuration", (_, _) => SaveConfiguration());
        _start = AddButton(root, "Save and start service", (_, _) => StartHost());
        _stop = AddButton(root, "Stop service", (_, _) => StopHost());
        Label(root, "The service is explicitly user-started, does not auto-restart, and stays visible through an ongoing notification. No live AI provider is configured in this host.", 14);

        try
        {
            _hostPin = ReadHostPin();
            _signer.Text = $"Host signing certificate SHA-256\n{_hostPin}";
        }
        catch (Exception) { _signer.Text = "Host signing certificate could not be verified."; }
        try
        {
            var config = HostConfigurationStore.Load(this);
            _fixture.Checked = config.FixtureEnabled;
            _files.Checked = config.FileTransfersEnabled;
            _fixtureTools.Checked = config.FixtureEnabled && config.FixtureToolsEnabled;
            _grants.Text = string.Join("\n", config.Clients.Select(client => $"{client.PackageName}={client.CertificateSha256}"));
            _configurationReadable = true;
        }
        catch (Exception)
        {
            _configurationReadable = false;
            // Do not change the actual lifecycle state if a settings Activity cannot read the file.
        }
        Refresh();
    }

    protected override void OnStart()
    {
        base.OnStart();
        HostProcess.Changed += Refresh;
        Refresh();
    }

    protected override void OnStop()
    {
        HostProcess.Changed -= Refresh;
        base.OnStop();
    }

    private void Refresh()
    {
        var editable = _configurationReadable && HostProcess.Phase == HostPhase.Stopped;
        _status.Text = _configurationReadable ? HostProcess.Status : HostProcess.Status + "\nConfiguration could not be read. Clear local app data only if you intend to reset grants and stored tasks/files.";
        _grants.Enabled = editable;
        _fixture.Enabled = editable;
        _files.Enabled = editable;
        _fixtureTools.Enabled = editable && _fixture.Checked;
        _diagnostic.Enabled = editable && _hostPin is not null;
        _save.Enabled = editable;
        _start.Enabled = editable && _hostPin is not null;
        _stop.Enabled = HostProcess.Phase is HostPhase.Running or HostPhase.Starting;
    }

    private string ReadHostPin()
    {
        var info = PackageManager?.GetPackageInfo(PackageName!, PackageInfoFlags.SigningCertificates);
        var signers = info?.SigningInfo?.GetApkContentsSigners();
        if (signers is not { Length: 1 } || signers[0].ToByteArray() is not { Length: > 0 } certificate)
            throw new InvalidOperationException("The host must have exactly one current signing certificate.");
        return Convert.ToHexString(SHA256.HashData(certificate));
    }

    private void CopyHostPin()
    {
        if (_hostPin is not null && GetSystemService(ClipboardService) is global::Android.Content.ClipboardManager clipboard)
            clipboard.PrimaryClip = ClipData.NewPlainText("Host certificate SHA-256", _hostPin);
    }

    private void AddDiagnosticClient()
    {
        if (_hostPin is null || HostProcess.Phase != HostPhase.Stopped) return;
        const string package = "com.laveyana.ai.diagnostic";
        var lines = (_grants.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Any(line => line.StartsWith(package + "=", StringComparison.Ordinal))) return;
        _grants.Text = string.Join("\n", lines.Append($"{package}={_hostPin}"));
    }

    private bool SaveConfiguration()
    {
        if (!_configurationReadable || HostProcess.Phase != HostPhase.Stopped) return false;
        try
        {
            _ = HostConfigurationStore.Edit(this, _fixture.Checked, _files.Checked, _fixtureTools.Checked, _grants.Text ?? "");
            HostProcess.SetPhase(HostPhase.Stopped, "Configuration saved. Service stopped.");
            return true;
        }
        catch (Exception)
        {
            // The grant text and stored credentials must not be copied into exception/UI logs.
            HostProcess.SetPhase(HostPhase.Stopped, "Configuration was not saved. Check exact package names, unique entries and 64-character SHA-256 fingerprints.");
            return false;
        }
    }

    private void StartHost()
    {
        if (!SaveConfiguration()) return;
        try
        {
            HostForegroundService.EnsureNotificationChannel(this);
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 1);
                HostProcess.SetPhase(HostPhase.Stopped, "Grant notification permission, then tap start again.");
                return;
            }
            if (!HostForegroundService.CanShowNotification(this))
            {
                HostProcess.SetPhase(HostPhase.Stopped, "Enable local AI service notifications in Android settings, then retry.");
                return;
            }
            HostProcess.SetPhase(HostPhase.Starting, "Starting service…");
            using var intent = new Intent(this, typeof(HostForegroundService)).SetAction(HostForegroundService.StartAction);
            if (StartForegroundService(intent) is null) throw new InvalidOperationException("Unable to start the foreground service.");
        }
        catch (Exception)
        {
            HostProcess.SetPhase(HostPhase.Stopped, "Android did not allow the foreground service to start. Retry while the app is visible.");
        }
    }

    private void StopHost()
    {
        try
        {
            using var intent = new Intent(this, typeof(HostForegroundService)).SetAction(HostForegroundService.StopAction);
            StartService(intent);
        }
        catch (Exception) { Toast.MakeText(this, "Could not send the stop command. Use the notification or Android settings.", ToastLength.Long)?.Show(); }
    }

    private TextView Label(LinearLayout parent, string text, float size)
    {
        var label = new TextView(this) { Text = text, TextSize = size };
        parent.AddView(label);
        return label;
    }

    private Button AddButton(LinearLayout parent, string text, EventHandler handler)
    {
        var button = new Button(this) { Text = text };
        button.Click += handler;
        parent.AddView(button);
        return button;
    }
}
