// Ведущая программа общих сценариев (conformance/scenarios.json) для библиотеки C#.
// Читает описание сценария (файл из аргумента), выполняет вызовы библиотеки и печатает одну строку JSON: результаты
// операций, ход выполнения и ошибки в виде, общем для всех пяти языков.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vub.Video;

var spec = JsonNode.Parse(File.ReadAllText(args[0]))!;
var work = (string)spec["workdir"]!;
var events = new JsonArray();
var clients = new Dictionary<string, VubClient>();

VubClient ClientOf(string name)
{
    if (clients.TryGetValue(name, out var existing))
    {
        return existing;
    }
    var conf = spec["clients"]![name]!;
    var o = spec["options"]!;
    var made = new VubClient(new VubOptions
    {
        Key = (string?)conf["key"],
        Project = (int)conf["project"]!,
        BaseUrl = (string)spec["base_url"]!,
        PollInterval = o["poll_interval"] is { } p ? TimeSpan.FromSeconds((double)p) : null,
        MinPollInterval = TimeSpan.FromSeconds(o["min_poll_interval"] is { } m ? (double)m : 0.0),
        RetryDelay = o["retry_delay"] is { } r ? TimeSpan.FromSeconds((double)r) : TimeSpan.FromSeconds(1),
        MaxAttempts = (int?)o["max_attempts"] ?? 10,
        BusyAttempts = (int?)o["busy_attempts"] ?? 4,
        WaitCreditTimeout = (bool?)o["wait_credit_timeout"] ?? false,
    });
    clients[name] = made;
    return made;
}

void OnProgress(Progress e) => events.Add(new JsonArray(e.Percent, e.State, e.QueuePosition, e.Text));

JsonNode? Num(double? v) => v is null ? null : JsonValue.Create(v.Value);

JsonObject PlainTask(TaskInfo t) => new()
{
    ["task"] = t.Id, ["state"] = t.State, ["url"] = t.Url, ["file_name"] = t.FileName, ["price"] = Num(t.Price),
    ["spent"] = Num(t.Spent), ["progress"] = t.Progress, ["status_text"] = t.StatusText,
    ["queue_position"] = t.QueuePosition, ["expires_at"] = t.ExpiresAt,
};

JsonObject ErrorOf(VubException e)
{
    var credits = e as InsufficientCreditsException;
    var timeout = e as CreditTimeoutException;
    return new JsonObject
    {
        ["kind"] = e.Kind, ["items_done"] = e.Items.Count, ["code"] = e.Code, ["status"] = e.Status, ["message"] = e.Text, ["field"] = e.Field,
        ["retry_after"] = Num(e.RetryAfter), ["task"] = e.TaskId, ["state"] = (e as TaskFailedException)?.State,
        ["price"] = Num(credits?.Price), ["balance"] = Num(credits?.Balance), ["remaining"] = Num(credits?.Remaining),
        ["lifted_by_top_up"] = credits?.LiftedByTopUp ?? timeout?.LiftedByTopUp,
        ["reserve"] = Num(credits?.Reserve), ["request_id"] = e.RequestId,
    };
}

int PeakKib()
{
    var line = File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("VmHWM:", StringComparison.Ordinal));
    return line is null ? 0 : int.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
}

async Task<JsonNode?> Run(JsonNode op)
{
    var client = ClientOf((string?)op["client"] ?? "main");
    var files = new Dictionary<string, string>();
    foreach (var entry in op["files"]?.AsObject() ?? new JsonObject())
    {
        files[entry.Key] = Path.Combine(work, entry.Value!.GetValue<string>());
    }
    var options = new CreateOptions { Files = files, OnProgress = OnProgress, Timeout = op["timeout"] is { } t ? TimeSpan.FromSeconds((double)t) : null };
    var file = op["file"] is { } f ? Path.Combine(work, f.GetValue<string>()) : "";
    var task = (string?)op["task"] ?? "";
    switch ((string)op["op"]!)
    {
        case "create_and_wait":
            return PlainTask(await client.CreateAndWaitAsync(file, options));
        case "upload":
            var u = await client.UploadAsync(file, options);
            return new JsonObject { ["task"] = u.Id, ["state"] = u.State, ["expires_at"] = u.ExpiresAt };
        case "quote":
            var q = await client.QuoteAsync(task);
            return new JsonObject { ["price"] = q.Price, ["reserve"] = q.Reserve, ["balance"] = q.Balance, ["remaining"] = Num(q.Remaining), ["enough"] = q.Enough };
        case "confirm":
            var c = await client.ConfirmAsync(task);
            return new JsonObject { ["task"] = c.Id, ["state"] = c.State, ["price"] = c.Price, ["balance"] = c.Balance, ["queue_position"] = c.QueuePosition };
        case "status":
            return PlainTask(await client.StatusAsync(task));
        case "wait":
            return PlainTask(await client.WaitAsync(task, OnProgress, options.Timeout));
        case "download":
            var saved = await client.DownloadAsync(task, Path.Combine(work, (string)op["path"]!));
            var data = File.ReadAllBytes(saved);
            return new JsonObject { ["path"] = (string)op["path"]!, ["size"] = data.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() };
        case "cancel":
            var x = await client.CancelAsync(task);
            return new JsonObject { ["task"] = x.Id, ["state"] = x.State, ["refunded"] = x.Refunded, ["balance"] = x.Balance };
        case "cancel_many":
            var (items, balance) = await client.CancelManyAsync(op["tasks"]!.AsArray().Select(n => (string)n!));
            return new JsonObject
            {
                ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["task"] = i.Id, ["state"] = i.State, ["refunded"] = i.Refunded, ["error"] = i.Error }).ToArray()),
                ["balance"] = balance,
            };
        case "projects":
            var projects = await client.ProjectsAsync();
            return new JsonObject
            {
                ["projects"] = new JsonArray(projects.Select(p => (JsonNode)new JsonObject { ["number"] = p.Number, ["name"] = p.Name }).ToArray()),
            };
        case "balance":
            var b = await client.BalanceAsync();
            return new JsonObject { ["balance"] = b.Amount, ["remaining"] = Num(b.Remaining) };
        case "create_many":
            var count = (int)op["count"]!;
            var source = Enumerable.Range(0, count).Select(_ => Path.Combine(work, (string)op["file"]!));
            int done = 0, failures = 0;
            await foreach (var outcome in client.CreateManyAsync(source, (int?)op["concurrency"] ?? 100))
            {
                if (outcome.Result is not null) { done++; } else { failures++; }
            }
            return new JsonObject { ["count"] = count, ["done"] = done, ["errors"] = failures };
        default:
            throw new InvalidOperationException("unknown op " + op["op"]);
    }
}

var results = new JsonArray();
foreach (var op in spec["ops"]!.AsArray())
{
    try
    {
        results.Add(new JsonObject { ["ok"] = true, ["value"] = await Run(op!) });
    }
    catch (VubException failure)
    {
        results.Add(new JsonObject { ["ok"] = false, ["error"] = ErrorOf(failure) });
    }
}
Console.WriteLine(new JsonObject { ["results"] = results, ["events"] = events, ["peak_kib"] = PeakKib() }.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
