using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Content;
using Laveyana.AI.Android.Host;
using Laveyana.AI.Security;

namespace Laveyana.AI.Android.App;

internal enum HostPhase { Stopped, Starting, Running, Stopping }

/// <summary>Process-scoped foreground control. All transitions occur on the Android main looper.</summary>
internal static class HostProcess
{
    public static HostPhase Phase { get; private set; }
    public static string Status { get; private set; } = "Service stopped.";
    public static HostComposition? Composition { get; set; }
    public static HostTransportService? Transport { get; set; }
    public static HostForegroundService? Controller { get; set; }
    public static event Action? Changed;

    public static void SetPhase(HostPhase phase, string status)
    {
        Phase = phase;
        Status = status;
        Changed?.Invoke();
    }
}

/// <summary>Exported Binder endpoint. External start commands never grant authority to activate it.</summary>
[Service(Name = "com.laveyana.ai.HostTransportService", Exported = true, Permission = "com.laveyana.ai.permission.BIND_AI")]
public sealed class HostTransportService : AndroidAiService
{
    private HostComposition? _composition;
    private bool _active;
    protected override bool StartTransportOnCreate => false;
    protected override bool EnableDurableTasks => true;
    protected override IAiClient CreateRuntime() => RequireComposition().Runtime;
    protected override AiServiceAccessControl CreateAccessControl() => RequireComposition().Access;
    protected override IEnumerable<AndroidClientGrant> GetClientGrants() => RequireComposition().Grants;
    protected override IEnumerable<string> GetAttachmentClientIds() => RequireComposition().AttachmentClientIds;
    protected override Func<AiServiceClientRegistration, IAiRichClient?>? CreateRichClientFactory(
        AiServiceAccessControl access, AiAttachmentStore? attachments)
    {
        var composition = RequireComposition();
        if (!ReferenceEquals(access, composition.Access)) throw new InvalidOperationException("Mismatched host composition.");
        if (!composition.FixtureEnabled) return null;
        // Capture this generation, not mutable service state. Every invocation uses the verified registration.
        return owner => new AiRichRuntime(composition.Registry, access, owner, attachments, composition.ToolPolicyFor(owner));
    }
    private HostComposition RequireComposition() => _composition ?? throw new InvalidOperationException("The foreground controller did not activate this service.");

    public override void OnCreate()
    {
        base.OnCreate();
        HostProcess.Transport = this;
        ActivateIfEnabled();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (HostProcess.Composition is null) StopSelf(startId);
        else ActivateIfEnabled();
        return StartCommandResult.NotSticky;
    }

    private void ActivateIfEnabled()
    {
        if (_active || HostProcess.Composition is not { } composition) return;
        try
        {
            _composition = composition;
            StartTransport();
            _active = true;
            HostProcess.SetPhase(HostPhase.Running, "Service running. Only configured signed clients are allowed.");
        }
        catch (Exception)
        {
            _composition = null;
            HostProcess.Controller?.TransportFault();
        }
    }

    internal Task DeactivateAsync()
    {
        _active = false;
        _composition = null;
        return StopTransportAsync();
    }

    public override void OnDestroy()
    {
        var unexpectedlyActive = _active && HostProcess.Composition is not null;
        _active = false;
        _composition = null;
        if (ReferenceEquals(HostProcess.Transport, this)) HostProcess.Transport = null;
        base.OnDestroy();
        if (unexpectedlyActive) HostProcess.Controller?.TransportFault();
    }
}

/// <summary>Non-exported foreground lifecycle, accessible only to the host app and its notification action.</summary>
[Service(Name = "com.laveyana.ai.HostForegroundService", Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed class HostForegroundService : Service
{
    internal const string StartAction = "com.laveyana.ai.START";
    internal const string StopAction = "com.laveyana.ai.STOP";
    private const string ChannelId = "local-ai-service";
    private const int NotificationId = 8241;
    private bool _stopping;
    private bool _destroyed;
    private bool _foreground;
    private string _finalStatus = "Service stopped.";

    public override void OnCreate()
    {
        base.OnCreate();
        HostProcess.Controller = this;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopAction)
        {
            BeginStop("Service stopped.");
            return StartCommandResult.NotSticky;
        }
        if (intent?.Action != StartAction)
        {
            BeginStop("Service stopped.");
            return StartCommandResult.NotSticky;
        }
        if (_stopping || _foreground) return StartCommandResult.NotSticky;
        try
        {
            EnsureNotificationChannel(this);
            using var notification = BuildNotification();
            if (OperatingSystem.IsAndroidVersionAtLeast(34)) StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else StartForeground(NotificationId, notification);
            _foreground = true;
            if (!CanShowNotification(this)) throw new InvalidOperationException("Enable service notifications before starting the host.");
            HostProcess.SetPhase(HostPhase.Starting, "Starting service…");
            HostProcess.Composition = HostComposition.Create(HostConfigurationStore.Load(this));
            using var transport = new Intent(this, typeof(HostTransportService));
            if (StartService(transport) is null) throw new InvalidOperationException("Binder service could not be started.");
        }
        catch (Exception)
        {
            BeginStop("The service could not start. Check notifications and configuration, then retry.");
        }
        return StartCommandResult.NotSticky;
    }

    internal static void EnsureNotificationChannel(Context context)
    {
        using var channel = new NotificationChannel(ChannelId, "Local AI service", NotificationImportance.Low)
        {
            Description = "Shows when the local AI service accepts requests."
        };
        (context.GetSystemService(NotificationService) as NotificationManager ?? throw new InvalidOperationException("Notifications are unavailable.")).CreateNotificationChannel(channel);
    }

    internal static bool CanShowNotification(Context context)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && context.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            return false;
        var manager = context.GetSystemService(NotificationService) as NotificationManager;
        return manager?.AreNotificationsEnabled() == true && manager.GetNotificationChannel(ChannelId)?.Importance is { } importance && importance != NotificationImportance.None;
    }

    private Notification BuildNotification()
    {
        using var openIntent = new Intent(this, typeof(MainActivity));
        using var stopIntent = new Intent(this, typeof(HostForegroundService)).SetAction(StopAction);
        using var open = PendingIntent.GetActivity(this, 1, openIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var stop = PendingIntent.GetService(this, 2, stopIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(this, ChannelId);
        builder.SetContentTitle("Laveyana AI service is active")
            .SetContentText("Approved applications can access the local AI host.")
            .SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetContentIntent(open);
        using var icon = global::Android.Graphics.Drawables.Icon.CreateWithResource(this,
            global::Android.Resource.Drawable.IcMenuCloseClearCancel);
        using var action = new Notification.Action.Builder(icon, "Stop", stop).Build();
        builder.AddAction(action);
        return builder.Build();
    }

    internal void TransportFault() => BeginStop("The Binder service stopped unexpectedly. Start it again when ready.");

    private void BeginStop(string finalStatus)
    {
        if (_stopping || _destroyed) return;
        _stopping = true;
        HostProcess.Composition = null; // No service instance may activate after this point.
        HostProcess.SetPhase(HostPhase.Stopping, "Stopping service…");
        Task completion;
        try { completion = HostProcess.Transport?.DeactivateAsync() ?? Task.CompletedTask; }
        catch (Exception) { completion = Task.FromException(new InvalidOperationException("Transport shutdown failed.")); }
        _ = FinishStopAsync(completion, finalStatus);
    }

    private async Task FinishStopAsync(Task completion, string finalStatus)
    {
        try { await completion.ConfigureAwait(false); }
        catch (Exception) { finalStatus = "The service stopped with a shutdown error."; }
        // Final Android lifecycle/state changes must execute on the main looper.
        using var handler = new Handler(Looper.MainLooper ?? throw new InvalidOperationException("Main looper is unavailable."));
        handler.Post(() =>
        {
            if (_destroyed || !ReferenceEquals(HostProcess.Controller, this)) return;
            using var transport = new Intent(this, typeof(HostTransportService));
            StopService(transport);
            if (_foreground) StopForeground(StopForegroundFlags.Remove);
            _foreground = false;
            _finalStatus = finalStatus;
            // Keep UI in Stopping until OnDestroy so a new start cannot target the dying instance.
            StopSelf();
        });
    }

    public override void OnDestroy()
    {
        _destroyed = true;
        if (ReferenceEquals(HostProcess.Controller, this))
        {
            HostProcess.Controller = null;
            HostProcess.Composition = null;
            // Fail closed on OS-initiated termination, even if clients still hold Binder references.
            try { _ = HostProcess.Transport?.DeactivateAsync(); }
            catch (Exception) { /* StopService still releases the started component. */ }
            using var transport = new Intent(this, typeof(HostTransportService));
            StopService(transport);
            HostProcess.SetPhase(HostPhase.Stopped, _stopping ? _finalStatus : "Service stopped by Android.");
        }
        if (_foreground) StopForeground(StopForegroundFlags.Remove);
        _foreground = false;
        base.OnDestroy();
    }
}
