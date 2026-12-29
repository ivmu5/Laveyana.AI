using System.Security.Cryptography;
using global::Android.App;
using global::Android.OS;
using global::Android.Text;
using global::Android.Util;
using global::Android.Widget;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Client;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Client;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.Android.Diagnostic;

[Activity(Name = "com.laveyana.ai.diagnostic.MainActivity", Label = "Laveyana AI Diagnostic", MainLauncher = true, Exported = true)]
public sealed class MainActivity : Activity
{
    private const string Tag = "LaveyanaAiDiagnostic";
    private const string Provider = "diagnostic.fixture";
    private const string Model = "diagnostic";
    private EditText _pin = null!;
    private TextView _status = null!;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _running;
    private bool _destroyed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var padding = (int)(16 * (Resources?.DisplayMetrics?.Density ?? 1));
        root.SetPadding(padding, padding, padding, padding);
        var scroll = new ScrollView(this);
        scroll.AddView(root);
        SetContentView(scroll);
        root.AddView(new TextView(this) { Text = "Expected host APK signing certificate SHA-256" });
        _pin = new EditText(this) { Hint = "64 hexadecimal characters", InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions };
        root.AddView(_pin);
        _status = new TextView(this) { Text = "Ready for local diagnostics." };
        root.AddView(_status);
        AddButton(root, "Discover host", "discover");
        AddButton(root, "Run full fixture checks", "suite");
        AddButton(root, "Run waiting stream (for host death test)", "wait");
        AddButton(root, "Occupy both fixture slots (for client death test)", "wait-slots");
        AddButton(root, "Run file transfer checks (requires host opt-in)", "attachments");
        AddButton(root, "Run rich file echo (requires file permission)", "rich-files");
        AddButton(root, "Run fixture tool data check (requires tool opt-in)", "rich-tools");
        AddButton(root, "Verify fixture tool is denied (tool opt-in off)", "rich-tools-denied");
        // Extras are an opt-in device test input. This diagnostic APK never accesses live providers.
        _pin.Text = Intent?.GetStringExtra("hostPin") ?? "";
        if (Intent?.GetStringExtra("scenario") is { } scenario)
            _ = RunAsync(scenario, Intent.GetStringExtra("runId") ?? "manual");
    }

    private void AddButton(LinearLayout root, string title, string scenario)
    {
        var button = new Button(this) { Text = title };
        button.Click += (_, _) => _ = RunAsync(scenario, "manual");
        root.AddView(button);
    }

    private void Report(string runId, string text)
    {
        Log.Info(Tag, $"{runId}|{text}");
        RunOnUiThread(() => { if (!_destroyed) _status.Text += "\n" + text; });
    }

    private async Task RunAsync(string scenario, string runId)
    {
        if (_running || runId.Length > 80 || !runId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) return;
        _running = true;
        _status.Text = "Running diagnostic…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var pin = new AndroidSignerPin((_pin.Text ?? "").Replace(":", "", StringComparison.Ordinal).Trim());
            var discovery = new AndroidAiServiceDiscovery(this,
                new AndroidAiServiceOptions("com.laveyana.ai", "com.laveyana.ai.HostTransportService", pin, PackageVisibilityGuaranteed: true));
            var result = await discovery.DiscoverAsync(timeout.Token);
            Report(runId, $"DISCOVERY {result.Status}");
            if (scenario == "discover") { Report(runId, "PASS discover"); return; }
            if (scenario.StartsWith("expect-", StringComparison.Ordinal))
            {
                Assert(result.Status.ToString() == scenario[7..], "unexpected discovery status");
                // Confirm Android router does not fall back for installed but disabled/denied/invalid hosts.
                var embeddedCreated = false;
                var router = new AiClientRouter(AiClientMode.Auto, discovery, () => { embeddedCreated = true; throw new InvalidOperationException("Embedded fallback was called."); });
                if (result.Status != AiServiceStatus.NotInstalled)
                {
                    try { await router.GetModelsAsync(Provider, timeout.Token); throw new InvalidOperationException("Router unexpectedly used a service."); }
                    catch (AiServiceConnectionException) { }
                    Assert(!embeddedCreated, "embedded fallback must not run");
                }
                else
                {
                    try { await router.GetModelsAsync(Provider, timeout.Token); }
                    catch (InvalidOperationException) when (embeddedCreated) { }
                    Assert(embeddedCreated, "confirmed absence must allow embedded fallback");
                }
                Report(runId, "PASS " + scenario);
                return;
            }
            Assert(result.Status == AiServiceStatus.Available && result.Client is not null, "authorized host unavailable");
            var client = result.Client!;
            if (scenario is "wait" or "wait-slots")
            {
                var waiting = 0;
                var router = new AiClientRouter(AiClientMode.Auto, discovery,
                    () =>
                    {
                        Report(runId, "UNEXPECTED FALLBACK");
                        throw new InvalidOperationException("Embedded fallback was called.");
                    });
                async Task WaitAsync()
                {
                    await foreach (var item in router.StreamAsync(Request("wait"), timeout.Token))
                        if (item.Text == "waiting")
                        {
                            var count = Interlocked.Increment(ref waiting);
                            Report(runId, scenario == "wait" ? "WAITING" : $"WAITING {count}");
                        }
                }
                if (scenario == "wait") await WaitAsync();
                else await Task.WhenAll(WaitAsync(), WaitAsync());
                Report(runId, "PASS " + scenario);
                return;
            }
            if (scenario is "rich-tools" or "rich-tools-denied")
            {
                Assert(client is IAiRichClient, "rich inference unavailable");
                var rich = (IAiRichClient)client;
                var request = RichRequest() with { Tools = [new("diagnostic_echo", "Synthetic fixture tool", "{\"type\":\"object\"}")] };
                if (scenario == "rich-tools-denied")
                {
                    try { await foreach (var _ in rich.StreamRichAsync(request, timeout.Token)) { }
                        throw new InvalidOperationException("Tool permission not enforced."); }
                    catch (AiException exception) when (exception.Code == AiErrorCode.AuthorizationDenied) { }
                }
                else
                {
                    var events = await CollectRichAsync(rich, request, timeout.Token);
                    Assert(events.Count(item => item.Kind == AiRichEventKind.ToolCall) == 1 &&
                        events.Single(item => item.Kind == AiRichEventKind.ToolCall).ToolCall is { Name: "diagnostic_echo", ArgumentsJson: "{\"value\":\"fixture\"}" } &&
                        events.All(item => item.Kind != AiRichEventKind.Attachment), "fixture tool data mismatch");
                }
                Report(runId, "PASS " + scenario);
                return;
            }
            if (scenario is "attachments" or "attachments-denied" or "rich-files")
            {
                Assert(client is IAiAttachmentClient, "attachment extension unavailable");
                var attachments = (IAiAttachmentClient)client;
                if (scenario == "attachments-denied")
                {
                    try { await attachments.ListAttachmentsAsync(timeout.Token); throw new InvalidOperationException("File permission not enforced."); }
                    catch (AiException exception) when (exception.Code is AiErrorCode.AuthorizationDenied or AiErrorCode.CapabilityNotSupported) { }
                }
                else if (scenario == "rich-files")
                {
                    Assert(client is IAiRichClient, "rich inference unavailable");
                    await CheckAttachmentsAsync(attachments, timeout.Token, (IAiRichClient)client);
                }
                else await CheckAttachmentsAsync(attachments, timeout.Token);
                Report(runId, "PASS " + scenario);
                return;
            }
            Assert(scenario == "suite", "unknown diagnostic scenario");
            var models = await client.GetModelsAsync(Provider, timeout.Token);
            Assert(models.Count == 1 && models[0].Id == Model, "catalog mismatch");
            Report(runId, "PASS catalog");
            await CheckStreamAsync(client, timeout.Token);
            Report(runId, "PASS stream");
            await ExpectDeniedAsync(client, Request("ok") with { AccountId = "other" }, timeout.Token);
            await ExpectDeniedAsync(client, Request("ok") with { SessionId = "unowned" }, timeout.Token);
            Report(runId, "PASS account and session denial");
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                await using var stream = client.StreamAsync(Request("wait"), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
                Assert(await stream.MoveNextAsync() && stream.Current.Text == "waiting", "waiting stream did not start");
                cancellation.Cancel();
                try { await stream.MoveNextAsync(); throw new InvalidOperationException("Cancellation was ignored."); }
                catch (System.OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
            await CheckStreamAsync(client, timeout.Token);
            Report(runId, "PASS cancellation and subsequent request");
            await Task.WhenAll(CheckStreamAsync(client, timeout.Token), CheckStreamAsync(client, timeout.Token));
            Report(runId, "PASS concurrent requests");
            Assert(client is IAiRichClient, "rich inference unavailable");
            var richText = await CollectRichAsync((IAiRichClient)client, RichRequest(), timeout.Token);
            Assert(richText.All(item => item.Kind is AiRichEventKind.TextDelta or AiRichEventKind.Completed), "unexpected rich event");
            Report(runId, "PASS rich text");
            Assert(client is IAiTaskClient, "durable task extension unavailable");
            await CheckDurableAsync((IAiTaskClient)client, timeout.Token);
            Report(runId, "PASS durable task and cursor replay");
            Report(runId, "PASS suite");
        }
        catch (Exception exception)
        {
            // No provider text, request content or credentials are written to logcat.
            Report(runId, $"FAIL {scenario} {exception.GetType().Name}");
        }
        finally { _running = false; }
    }

    private static AiRequest Request(string text) => new(Guid.NewGuid(), Provider, Model, [new(AiRole.User, text)]);
    private static async Task CheckStreamAsync(IAiClient client, CancellationToken token)
    {
        var text = new System.Text.StringBuilder();
        var completed = 0;
        await foreach (var item in client.StreamAsync(Request("ok"), token))
        {
            if (item.Kind == AiStreamEventKind.TextDelta) text.Append(item.Text);
            else if (item.Kind == AiStreamEventKind.Completed) completed++;
        }
        Assert(text.ToString() == "diagnostic:ok" && completed == 1, "stream result mismatch");
    }
    private static async Task ExpectDeniedAsync(IAiClient client, AiRequest request, CancellationToken token)
    {
        try { await foreach (var _ in client.StreamAsync(request, token)) { } }
        catch (AiException exception) when (exception.Code == AiErrorCode.AuthorizationDenied) { return; }
        throw new InvalidOperationException("Unowned account/session request was accepted.");
    }
    private static async Task CheckDurableAsync(IAiTaskClient client, CancellationToken token)
    {
        var session = await client.CreateSessionAsync(Provider, Model, cancellationToken: token);
        var task = await client.SubmitAsync(session.Id, [new(AiRole.User, "ok")], cancellationToken: token);
        while (!task.IsTerminal)
        {
            await Task.Delay(50, token);
            task = await client.GetTaskAsync(task.Id, token);
        }
        Assert(task.Status == AiTaskStatus.Completed, "durable fixture did not complete");
        var cursor = 0;
        var text = new System.Text.StringBuilder();
        var completed = 0;
        while (true)
        {
            var page = await client.ReadEventsAsync(task.Id, cursor, 1, token);
            foreach (var value in page.Events)
            {
                Assert(value.Sequence == cursor + 1, "durable cursor gap");
                cursor = value.Sequence;
                if (value.Value.Kind == AiStreamEventKind.TextDelta) text.Append(value.Value.Text);
                else if (value.Value.Kind == AiStreamEventKind.Completed) completed++;
            }
            Assert(page.NextCursor == cursor, "durable cursor mismatch");
            if (!page.HasMore) break;
        }
        Assert(text.ToString() == "diagnostic:ok" && completed == 1, "durable output mismatch");
        var recovered = await client.ListTasksAsync(session.Id, token);
        Assert(recovered.Any(item => item.Id == task.Id), "durable task is not recoverable by listing");
        await client.DeleteTaskAsync(task.Id, token);
        await client.DeleteSessionAsync(session.Id, token);
    }

    private static AiRichRequest RichRequest() => new(Guid.NewGuid(), Provider, Model,
        [new(AiRole.User, [new(AiContentKind.Text, "ok")])]);

    private static async Task<List<AiRichStreamEvent>> CollectRichAsync(IAiRichClient client, AiRichRequest request, CancellationToken token)
    {
        var events = new List<AiRichStreamEvent>();
        await foreach (var item in client.StreamRichAsync(request, token)) events.Add(item);
        Assert(events.Count(item => item.Kind == AiRichEventKind.Completed) == 1 && events.Last().Kind == AiRichEventKind.Completed,
            "rich terminal mismatch");
        Assert(string.Concat(events.Where(item => item.Kind == AiRichEventKind.TextDelta).Select(item => item.Text)) == "diagnostic:rich",
            "rich text mismatch");
        return events;
    }

    private static async Task CheckAttachmentsAsync(IAiAttachmentClient client, CancellationToken token, IAiRichClient? rich = null)
    {
        var content = new byte[70 * 1024];
        for (var index = 0; index < content.Length; index++) content[index] = (byte)(index % 251);
        var hash = Convert.ToHexString(SHA256.HashData(content));
        var upload = await client.BeginUploadAsync(new("diagnostic.bin", "application/octet-stream", content.Length, hash), token);
        for (var offset = 0; offset < content.Length;)
        {
            var length = Math.Min(8 * 1024, content.Length - offset);
            upload = await client.WriteChunkAsync(upload.Id, offset, content.AsMemory(offset, length), token);
            offset += length;
            Assert(upload.NextOffset == offset, "upload cursor mismatch");
        }
        var item = await client.CompleteUploadAsync(upload.Id, token);
        Assert(item.Sha256 == hash && item.Length == content.Length, "attachment metadata mismatch");
        for (var offset = 0; offset < content.Length;)
        {
            var chunk = await client.ReadChunkAsync(item.Id, offset, 8 * 1024, token);
            Assert(chunk.Offset == offset && chunk.Bytes.Length > 0 && chunk.Bytes.SequenceEqual(content.Skip(offset).Take(chunk.Bytes.Length)), "download mismatch");
            offset += chunk.Bytes.Length;
            Assert(chunk.IsLast == (offset == content.Length), "download final marker mismatch");
        }
        if (rich is not null)
        {
            var request = RichRequest() with
            {
                Messages = [new(AiRole.User, [new(AiContentKind.File, AttachmentId: item.Id)])]
            };
            var events = await CollectRichAsync(rich, request, token);
            var output = events.Single(value => value.Kind == AiRichEventKind.Attachment).Attachment ??
                throw new InvalidOperationException("Missing rich attachment.");
            Assert(output.Id != item.Id && output.Sha256 == hash && output.Length == item.Length &&
                events.All(value => value.Kind != AiRichEventKind.ToolCall), "rich attachment metadata mismatch");
            for (var offset = 0; offset < content.Length;)
            {
                var chunk = await client.ReadChunkAsync(output.Id, offset, 8 * 1024, token);
                Assert(chunk.Offset == offset && chunk.Bytes.Length > 0 && chunk.Bytes.SequenceEqual(content.Skip(offset).Take(chunk.Bytes.Length)), "rich file echo mismatch");
                offset += chunk.Bytes.Length;
                Assert(chunk.IsLast == (offset == content.Length), "rich file final marker mismatch");
            }
            await client.DeleteAsync(output.Id, token);
        }
        await client.DeleteAsync(item.Id, token);
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    protected override void OnDestroy()
    {
        _destroyed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnDestroy();
    }
}
