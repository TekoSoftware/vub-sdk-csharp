// Клиент публичного API «Видео»: порядок «адрес - передача файла - подтверждение - ход - ссылка».
//
// Библиотека не считает и не присылает хэш, размер, тип, расширение и имя файла, ключа повтора нет: она передаёт файл
// потоком и называет серверу только номер проекта, названия настроек и номера заданий.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vub.Video;

/// <summary>Клиент одного API-ключа и одного проекта. Безопасен для одновременного использования из многих потоков.</summary>
public sealed class VubClient
{
    public const string DefaultUrl = "https://cloud.videouniquebooster.com";
    public const string Reconnecting = "Переподключаюсь";
    // Сервер отвечает на опрос одного задания не чаще раза в 2 секунды: пауза между запросами хода не меньше.
    private static readonly TimeSpan MinPoll = TimeSpan.FromSeconds(2);
    private const string Api = "/api/v1";
    private const int Batch = 100;
    private const int ConfirmRepeats = 60;
    private static readonly TimeSpan MaxServerPause = TimeSpan.FromSeconds(60);
    // Пауза после отказа по пределу, если сервер не назвал срок.
    private const double LimitPause = 60;

    private readonly string _key;
    private readonly string _root;
    private readonly int _project;
    private readonly VubOptions _o;
    private readonly HttpClient _http;

    public VubClient(VubOptions options)
    {
        var key = string.IsNullOrEmpty(options.Key) ? Environment.GetEnvironmentVariable("VUB_KEY") : options.Key;
        if (string.IsNullOrEmpty(key))
        {
            throw new InvalidKeyException("no API key: set Options.Key or VUB_KEY", "no_key");
        }
        _key = key;
        _o = options;
        _project = options.Project;
        var root = options.BaseUrl ?? Environment.GetEnvironmentVariable("VUB_API_URL");
        _root = (string.IsNullOrEmpty(root) ? DefaultUrl : root).TrimEnd('/');
        _http = options.Http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    private TimeSpan Backoff(int attempt) =>
        _o.RetryDelay * Math.Min(Math.Pow(2, attempt - 1), 32);

    private static async Task Sleep(TimeSpan d, CancellationToken ct)
    {
        if (d > TimeSpan.Zero)
        {
            await Task.Delay(d, ct).ConfigureAwait(false);
        }
    }

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    // --- запросы ----------------------------------------------------------------------------------------------

    private async Task<(int Status, double? Pause, JsonNode? Data)> Once(string method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), _root + Api + path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _key);
        request.Headers.TryAddWithoutValidation("User-Agent", "vub-video-csharp/0.1");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
        var raw = await reply.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        double? pause = null;
        var ident = reply.Headers.TryGetValues("X-Request-Id", out var ids) ? ids.FirstOrDefault() : null;
        if (reply.Headers.TryGetValues("Retry-After", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            pause = seconds;
        }
        JsonNode? data = null;
        try
        {
            data = raw.Length > 0 ? JsonNode.Parse(raw) : null;
        }
        catch (JsonException)
        {
            data = null;
        }
        // Идентификатор запроса из заголовка, если в теле ошибки его нет.
        if (!string.IsNullOrEmpty(ident) && data?["error"] is JsonObject failure && failure["request_id"] is null)
        {
            failure["request_id"] = ident;
        }
        return ((int)reply.StatusCode, pause, data);
    }

    private static bool IsNetwork(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException;

    /// <summary>
    /// Запрос API с повторами: обрыв связи и 502/504 повторяются attempts раз; «сервер занят» - BusyAttempts раз по срокам
    /// сервера; «подтверждение ещё идёт» - по сроку сервера. Повтор безопасен: подтверждение идемпотентно по номеру.
    /// </summary>
    private async Task<(int Status, JsonNode Data)> Call(string method, string path, JsonNode? body, CancellationToken ct, int? attempts = null)
    {
        var limit = attempts ?? _o.MaxAttempts;
        int lost = 0, broken = 0, waited = 0;
        while (true)
        {
            (int Status, double? Pause, JsonNode? Data) answer;
            try
            {
                answer = await Once(method, path, body, ct).ConfigureAwait(false);
                if (answer.Status is 502 or 504 || (answer.Status == 503 && answer.Data is null))
                {
                    throw new HttpRequestException($"HTTP {answer.Status}");
                }
            }
            catch (Exception failure) when (IsNetwork(failure, ct))
            {
                lost++;
                if (lost >= limit)
                {
                    throw new ConnectionLostException("no connection to the server: " + failure.Message);
                }
                await Sleep(Backoff(lost), ct).ConfigureAwait(false);
                continue;
            }
            if (answer.Status < 400)
            {
                return (answer.Status, answer.Data ?? new JsonObject());
            }
            if (answer.Status == 500 && method == "GET" && broken + 1 < limit)
            {
                // Пауза с двух RetryDelay: задание сервер отвечает не чаще раза в 2 секунды.
                broken++;
                await Sleep(Backoff(broken + 1), ct).ConfigureAwait(false);
                continue;
            }
            var error = Refusal(answer.Status, answer.Pause, answer.Data);
            var delay = ServerPause(error, waited);
            if (delay is null)
            {
                throw error;
            }
            waited++;
            await Sleep(delay.Value, ct).ConfigureAwait(false);
        }
    }

    private static VubException Refusal(int status, double? pause, JsonNode? data)
    {
        var made = Build(status, pause, data);
        if (data?["error"] is JsonObject error && (string?)error["request_id"] is { Length: > 0 } ident)
        {
            made.RequestId = ident;
        }
        return made;
    }

    private static VubException Build(int status, double? pause, JsonNode? data)
    {
        if (data?["error"] is not JsonObject error)
        {
            return new VubException($"HTTP {status}", $"http_{status}", status);
        }
        var code = (string?)error["code"] ?? $"http_{status}";
        var text = (string?)error["message"] ?? code;
        var after = (double?)error["retry_after"] ?? pause;
        var field = (string?)error["field"];
        switch (code)
        {
            case "invalid_key":
                return new InvalidKeyException(text, code, status, field, after);
            case "insufficient_rights" or "access_closed" or "api_disabled":
                return new AccessDeniedException(text, code, status, field, after);
            case "insufficient_credits":
                return new InsufficientCreditsException(text, code, status, field, after)
                {
                    Price = (double?)error["price"], Reserve = (double?)error["reserve"], Balance = (double?)error["balance"],
                    Remaining = (double?)error["remaining"], LiftedByTopUp = (bool?)error["lifted_by_top_up"] ?? true,
                };
            case "key_daily_limit":
                return new DailyLimitException(text, code, status, field, after)
                {
                    Price = (double?)error["price"], Reserve = (double?)error["reserve"], Balance = (double?)error["balance"],
                    Remaining = (double?)error["remaining"], LiftedByTopUp = (bool?)error["lifted_by_top_up"] ?? false,
                };
            case "credit_timeout":
                return new CreditTimeoutException(text, code, status, field, after) { LiftedByTopUp = (bool?)error["lifted_by_top_up"] ?? true };
            case "too_many_cancels":
                return new TooManyCancelsException(text, code, status, field, after);
            case "cancel_timeout":
                return new CancelTimeoutException(text, code, status, field, after);
            case "busy" or "storage_unavailable":
                return new BusyException(text, code, status, field, after);
            case "rate_limited" or "too_many_uploads":
                return new RateLimitedException(text, code, status, field, after);
            case "too_large" or "upload_missing" or "file_missing" or "unexpected_file" or "invalid_field":
                return new FileRejectedException(text, code, status, field, after);
            default:
                return new VubException(text, code, status, field, after);
        }
    }

    private TimeSpan? ServerPause(VubException error, int waited)
    {
        if (error.Code == "confirm_in_progress" && waited < ConfirmRepeats)
        {
            return error.RetryAfter is > 0 ? Seconds(Math.Min(error.RetryAfter.Value, 5)) : TimeSpan.FromSeconds(1);
        }
        if (error is BusyException && waited + 1 < _o.BusyAttempts)
        {
            var d = error.RetryAfter is { } s ? Seconds(s) : Backoff(waited + 1);
            return d < MaxServerPause ? d : MaxServerPause;
        }
        return null;
    }

    /// <summary>Любая ошибка после выдачи номера задания несёт этот номер.</summary>
    private static async Task<T> OfTask<T>(string task, Func<Task<T>> step)
    {
        try
        {
            return await step().ConfigureAwait(false);
        }
        catch (VubException failure)
        {
            failure.TaskId ??= task;
            throw;
        }
    }

    // --- шаги -------------------------------------------------------------------------------------------------

    /// <summary>Проекты аккаунта (не более 100): номер и название каждого.</summary>
    public async Task<IReadOnlyList<ProjectInfo>> ProjectsAsync(CancellationToken ct = default)
    {
        var (_, d) = await Call("GET", "/projects", null, ct).ConfigureAwait(false);
        return d["projects"]!.AsArray().Select(p => new ProjectInfo((int)p!["number"]!, (string)p["name"]!)).ToList();
    }

    /// <summary>Свободные кредиты и остаток суточного предела API-ключа (Remaining; null - предела нет).</summary>
    public async Task<Balance> BalanceAsync(CancellationToken ct = default)
    {
        var (_, d) = await Call("GET", "/balance", null, ct).ConfigureAwait(false);
        return new Balance((double)d["balance"]!, (double?)d["remaining"]);
    }

    /// <summary>
    /// Запрашивает адреса и передаёт файлы потоком. Задание не запущено, кредиты не списаны: дальше ConfirmAsync.
    /// OnProgress получает состояние credit_timeout, пока включён WaitCreditTimeout и библиотека ждёт срок сервера.
    /// </summary>
    public async Task<Upload> UploadAsync(string file, CreateOptions? options = null, CancellationToken ct = default)
    {
        var extra = options?.Files ?? new Dictionary<string, string>();
        var names = extra.Keys.Order(StringComparer.Ordinal).ToList();
        var sources = new List<(string Name, string Path)> { ("video", file) };
        sources.AddRange(names.Select(name => (name, extra[name])));
        // До первого запроса: нечитаемый файл не заводит задание и не выдаётся за обрыв связи.
        foreach (var (name, path) in sources)
        {
            CheckSource(name, path);
        }
        var body = new JsonObject { ["project"] = options?.Project ?? _project };
        if (names.Count > 0)
        {
            body["files"] = new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        }
        var data = await Issue(body, options?.OnProgress, ct).ConfigureAwait(false);
        await OfTask((string)data["task"]!, async () =>
        {
            foreach (var (name, path) in sources)
            {
                var slot = name == "video" ? data["upload"]!["video"]! : data["upload"]!["files"]![name]!;
                await PutAsync(slot, path, ct).ConfigureAwait(false);
            }
            return true;
        }).ConfigureAwait(false);
        return new Upload((string)data["task"]!, (string)data["state"]!, (string?)data["expires_at"]);
    }

    private async Task<JsonNode> Issue(JsonObject body, Action<Progress>? onProgress, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return (await Call("POST", "/uploads", body, ct).ConfigureAwait(false)).Data;
            }
            catch (CreditTimeoutException refusal) when (_o.WaitCreditTimeout)
            {
                onProgress?.Invoke(new Progress(0, "credit_timeout", refusal.Text, null, ""));
                await Sleep(Seconds(refusal.RetryAfter is > 0 ? refusal.RetryAfter.Value : 1), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Файл есть и читается.</summary>
    private static void CheckSource(string name, string path)
    {
        if (!File.Exists(path))
        {
            throw new FileRejectedException("file not found: " + path, "file_missing", null, name);
        }
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            probe.ReadByte();
        }
        catch (Exception cause) when (cause is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(path, name, cause);
        }
    }

    /// <summary>Ошибка чтения своего файла - не обрыв связи: повтор её не исправит.</summary>
    private static FileRejectedException Unreadable(string path, string? field, Exception cause) =>
        new($"the file cannot be read: {path}: {cause.Message}", "file_unreadable", null, field);

    /// <summary>Запоминает ошибку чтения файла: HttpClient вернул бы её как сбой связи.</summary>
    private sealed class DiskStream(FileStream file) : Stream
    {
        public Exception? Failed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => file.CanSeek;
        public override bool CanWrite => false;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return file.Read(buffer, offset, count);
            }
            catch (IOException cause)
            {
                Failed = cause;
                throw;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException cause)
            {
                Failed = cause;
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                file.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Файл запросом PUT по адресу из ответа сервера; оборванная передача повторяется по тому же адресу.</summary>
    private async Task PutAsync(JsonNode slot, string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var failure = await PutOnce(slot, path, ct).ConfigureAwait(false);
            if (failure is null)
            {
                return;
            }
            if (attempt >= _o.MaxAttempts)
            {
                throw new ConnectionLostException("the file was not delivered: " + failure);
            }
            await Sleep(Backoff(attempt), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Одна попытка: причина обрыва (повторить) или null; окончательный отказ - исключением.</summary>
    private async Task<string?> PutOnce(JsonNode slot, string path, CancellationToken ct)
    {
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception cause) when (cause is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(path, null, cause);
        }
        await using var stream = new DiskStream(file);
        using var request = new HttpRequestMessage(HttpMethod.Put, (string)slot["url"]!);
        request.Headers.ExpectContinue = false;
        using var content = new StreamContent(stream, 1 << 20);
        content.Headers.ContentLength = stream.Length;
        foreach (var header in slot["headers"]?.AsObject() ?? [])
        {
            content.Headers.TryAddWithoutValidation(header.Key, (string?)header.Value);
        }
        request.Content = content;
        try
        {
            using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var status = (int)reply.StatusCode;
            if (status < 300)
            {
                return null;
            }
            if (status < 500 && status is not (408 or 429))
            {
                throw new VubException($"the storage refused the file: HTTP {status}", $"storage_{status}", status);
            }
            return $"HTTP {status}";
        }
        catch (Exception failure) when (IsNetwork(failure, ct))
        {
            if (stream.Failed is { } disk)
            {
                throw Unreadable(path, null, disk);
            }
            return failure.Message;
        }
    }

    /// <summary>Цена задания после загрузки, без списания.</summary>
    public async Task<Quote> QuoteAsync(string task, CancellationToken ct = default)
    {
        var (_, d) = await OfTask(task, () => Call("POST", "/quote", new JsonObject { ["task"] = task }, ct)).ConfigureAwait(false);
        return new Quote((double)d["price"]!, (double)d["reserve"]!, (double)d["balance"]!, (double?)d["remaining"], (bool)d["enough"]!);
    }

    /// <summary>
    /// «Файл на месте»: сервер проверяет файл, считает цену, списывает кредиты и запускает задание. Ответ 202 - задание
    /// ждёт свободного потока (waiting): повторять подтверждение не нужно. Повтор после обрыва безопасен.
    /// </summary>
    public async Task<Confirmation> ConfirmAsync(string task, CancellationToken ct = default)
    {
        var (_, d) = await OfTask(task, () => Call("POST", $"/tasks/{task}/confirm", null, ct)).ConfigureAwait(false);
        return new Confirmation((string)d["task"]!, (string)d["state"]!, (double)d["price"]!, (double)d["balance"]!, (int?)d["queue_position"]);
    }

    /// <summary>Адрес, передача и подтверждение: задание запущено или ждёт в очереди.</summary>
    public async Task<Confirmation> CreateAsync(string file, CreateOptions? options = null, CancellationToken ct = default)
    {
        var upload = await UploadAsync(file, options, ct).ConfigureAwait(false);
        return await ConfirmAsync(upload.Id, ct).ConfigureAwait(false);
    }

    public async Task<TaskInfo> StatusAsync(string task, CancellationToken ct = default) =>
        TaskInfo.Of((await OfTask(task, () => Call("GET", $"/tasks/{task}", null, ct)).ConfigureAwait(false)).Data);

    /// <summary>
    /// Ждёт готовности. По умолчанию без предела по времени, в том числе в очереди (waiting); timeout - свой срок
    /// (WaitTimeoutException, задание продолжается). Обрыв связи и ответы 500-504 не ошибка: запросы хода повторяются.
    /// </summary>
    public async Task<TaskInfo> WaitAsync(string task, Action<Progress>? onProgress = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var deadline = timeout is { } t ? DateTime.UtcNow + t : (DateTime?)null;
        var watch = new Watch(task, onProgress);
        var lost = 0;
        while (true)
        {
            JsonNode data;
            try
            {
                data = (await Call("GET", $"/tasks/{task}", null, ct, 1).ConfigureAwait(false)).Data;
            }
            catch (RateLimitedException refused)
            {
                await PauseAfterRefusedPoll(refused, deadline, task, ct).ConfigureAwait(false);
                continue;
            }
            // Сбой сервера не теряет оплаченное задание; остальные отказы - ошибкой с номером.
            catch (VubException failure) when (failure is ConnectionLostException || failure.Status >= 500)
            {
                lost++;
                watch.Emit(watch.Percent, "reconnecting", Reconnecting, null);
                var delay = Backoff(Math.Min(lost, 6));
                var floor = _o.MinPollInterval ?? MinPoll;
                await Pause(failure.Status is not null && floor > delay ? floor : delay, deadline, task, ct).ConfigureAwait(false);
                continue;
            }
            catch (VubException failure)
            {
                failure.TaskId ??= task;
                throw;
            }
            lost = 0;
            var current = TaskInfo.Of(data);
            watch.OfStatus(current);
            if (current.State == "done")
            {
                return current;
            }
            if (current.State is "failed" or "cancelled" or "expired")
            {
                throw new TaskFailedException(current.ReasonText ?? $"the task is {current.State}", current.ReasonCode ?? current.State, current.State, task);
            }
            var pause = _o.PollInterval ?? Seconds(current.RetryAfter ?? 15);
            var least = _o.MinPollInterval ?? MinPoll;
            await Pause(pause > least ? pause : least, deadline, task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Опрос чаще раза в 2 секунды: выполнить пожелание сервера (RetryAfter), а не падать.</summary>
    private Task PauseAfterRefusedPoll(RateLimitedException refused, DateTime? deadline, string task, CancellationToken ct)
    {
        var floor = _o.MinPollInterval ?? MinPoll;
        var asked = refused.RetryAfter is { } after ? Seconds(after) : TimeSpan.Zero;
        return Pause(asked > floor ? asked : floor, deadline, task, ct);
    }

    private static async Task Pause(TimeSpan d, DateTime? deadline, string task, CancellationToken ct)
    {
        if (deadline is { } limit && DateTime.UtcNow + d >= limit)
        {
            throw new WaitTimeoutException("the wait limit is over, the task goes on: " + task, task);
        }
        await Sleep(d, ct).ConfigureAwait(false);
    }

    /// <summary>Главный вызов: создать видео и дождаться. TaskInfo.Url - ссылка на созданное видео (живёт 24 часа).</summary>
    public async Task<TaskInfo> CreateAndWaitAsync(string file, CreateOptions? options = null, CancellationToken ct = default)
    {
        var created = await CreateAsync(file, options, ct).ConfigureAwait(false);
        return await WaitAsync(created.Id, options?.OnProgress, options?.Timeout, ct).ConfigureAwait(false);
    }

    /// <summary>Скачивает созданное видео в path потоком. Принимает номер готового задания или ссылку из TaskInfo.Url.</summary>
    public async Task<string> DownloadAsync(string taskOrUrl, string path, CancellationToken ct = default)
    {
        if (taskOrUrl.StartsWith("http://", StringComparison.Ordinal) || taskOrUrl.StartsWith("https://", StringComparison.Ordinal))
        {
            return await Save(taskOrUrl, path, ct).ConfigureAwait(false);
        }
        TaskInfo current;
        while (true)
        {
            try
            {
                current = await StatusAsync(taskOrUrl, ct).ConfigureAwait(false);
                break;
            }
            catch (RateLimitedException refused)
            {
                // Сразу после WaitAsync этот запрос статуса идёт раньше, чем разрешает сервер.
                await PauseAfterRefusedPoll(refused, null, taskOrUrl, ct).ConfigureAwait(false);
            }
        }
        if (current.State != "done" || current.Url is null)
        {
            throw new VubException("the video is not ready: " + current.State, "not_ready", null, null, null, taskOrUrl);
        }
        return await OfTask(taskOrUrl, () => Save(current.Url, path, ct)).ConfigureAwait(false);
    }

    /// <summary>Скачивание по ссылке с повторами.</summary>
    private async Task<string> Save(string link, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var reply = await _http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)reply.StatusCode >= 500)
                {
                    throw new HttpRequestException($"HTTP {(int)reply.StatusCode}");
                }
                if ((int)reply.StatusCode >= 400)
                {
                    throw new VubException($"download refused: HTTP {(int)reply.StatusCode}", $"download_{(int)reply.StatusCode}", (int)reply.StatusCode);
                }
                await using (var output = File.Create(path + ".part"))
                {
                    await reply.Content.CopyToAsync(output, ct).ConfigureAwait(false);
                }
                File.Move(path + ".part", path, true);
                return path;
            }
            catch (Exception failure) when (IsNetwork(failure, ct))
            {
                if (attempt >= _o.MaxAttempts)
                {
                    throw new ConnectionLostException("the download was interrupted: " + failure.Message);
                }
                await Sleep(Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Отмена одного задания; повтор даёт те же значения. Refunded - возвращённые кредиты.</summary>
    public async Task<Cancelled> CancelAsync(string task, CancellationToken ct = default)
    {
        var (_, d) = await OfTask(task, () => Call("POST", $"/tasks/{task}/cancel", null, ct)).ConfigureAwait(false);
        return new Cancelled((string)d["task"]!, (string)d["state"]!, (double)d["refunded"]!, (double)d["balance"]!);
    }

    /// <summary>
    /// Отмена пачкой: до 100 номеров за запрос, длинный список библиотека делит сама. Отказ по номеру (not_found) - в
    /// CancelItem.Error, а не исключение. Возвращает результаты по номерам и баланс после последней пачки.
    /// Отказ запроса очередной пачки - исключение; результаты уже отменённых заданий - в его Items.
    /// </summary>
    public async Task<(IReadOnlyList<CancelItem> Items, double Balance)> CancelManyAsync(IEnumerable<string> tasks, CancellationToken ct = default)
    {
        var items = new List<CancelItem>();
        var balance = 0.0;
        try
        {
            foreach (var batch in tasks.Chunk(Batch))
            {
                var body = new JsonObject { ["tasks"] = new JsonArray(batch.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()) };
                var (_, d) = await Call("POST", "/tasks/cancel", body, ct).ConfigureAwait(false);
                foreach (var row in d["results"]!.AsArray())
                {
                    items.Add(new CancelItem((string)row!["task"]!, (string?)row["state"], (double?)row["refunded"] ?? 0, (string?)row["error"]?["code"]));
                }
                balance = (double?)d["balance"] ?? 0;
            }
        }
        catch (VubException failure)
        {
            failure.Items = items;
            throw;
        }
        return (items, balance);
    }

    // --- много файлов -----------------------------------------------------------------------------------------

    /// <summary>
    /// Создаёт видео из череды файлов (список или перечисление любой длины). Одновременно идёт не больше concurrency
    /// заданий (по умолчанию 100 - пул потоков аккаунта); файлы берутся по одному, память от числа файлов не растёт.
    /// Итоги отдаются по мере готовности. Ошибка файла - в Outcome.Error, номер задания - в Outcome.Error.TaskId. Выход из
    /// цикла останавливает выдачу новых заданий, идущие дождутся конца.
    /// Отказ по пределу (rate_limited, too_many_uploads) - не ошибка файла: библиотека
    /// ждёт срок сервера и повторяет тот же шаг, новые файлы на это время не берёт. Функция onProgress получает
    /// состояние rate_limited. Выход из цикла и отмена ct прерывают это ожидание.
    /// </summary>
    public async IAsyncEnumerable<Outcome> CreateManyAsync(
        IEnumerable<string> files,
        int concurrency = 100,
        TimeSpan? timeout = null,
        Action<Progress>? onProgress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var limit = Math.Max(1, concurrency);
        var pending = new HashSet<Task<Outcome>>();
        using var source = files.GetEnumerator();
        var ended = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new Gate(stop.Token);
        try
        {
            while (true)
            {
                while (!ended && pending.Count < limit && gate.Left == TimeSpan.Zero)
                {
                    if (!source.MoveNext())
                    {
                        ended = true;
                        break;
                    }
                    pending.Add(One(source.Current, gate, timeout, onProgress, ct));
                }
                if (pending.Count == 0)
                {
                    if (ended)
                    {
                        yield break;
                    }
                    await gate.Wait().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    continue;
                }
                if (!ended && gate.Left > TimeSpan.Zero)
                {
                    // Срок паузы вышел - снова берутся файлы, не дожидаясь конца идущих.
                    using var reopened = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var open = Task.Delay(gate.Left, reopened.Token);
                    var first = await Task.WhenAny(pending.Append(open)).ConfigureAwait(false);
                    await reopened.CancelAsync().ConfigureAwait(false);
                    if (first == open)
                    {
                        ct.ThrowIfCancellationRequested();
                        continue;
                    }
                }
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                yield return await finished.ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending.Select(p => p.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
        }
    }

    private async Task<Outcome> One(string path, Gate gate, TimeSpan? timeout, Action<Progress>? onProgress, CancellationToken ct)
    {
        try
        {
            var options = new CreateOptions { OnProgress = onProgress, Timeout = timeout };
            var upload = await Through(gate, () => UploadAsync(path, options, ct), onProgress, "").ConfigureAwait(false);
            await Through(gate, () => ConfirmAsync(upload.Id, ct), onProgress, upload.Id).ConfigureAwait(false);
            return new Outcome(path, await WaitAsync(upload.Id, onProgress, timeout, ct).ConfigureAwait(false), null);
        }
        catch (VubException failure)
        {
            return new Outcome(path, null, failure);
        }
    }

    /// <summary>Шаг череды через общую паузу: отказ по пределу ждёт срок сервера и повторяет тот же шаг.</summary>
    private async Task<T> Through<T>(Gate gate, Func<Task<T>> step, Action<Progress>? onProgress, string task)
    {
        RateLimitedException? refusal = null;
        while (true)
        {
            if (!await gate.Wait().ConfigureAwait(false))
            {
                throw refusal ?? new RateLimitedException("the run was stopped during the pause of the limit", "rate_limited", null, null, null) { TaskId = task.Length > 0 ? task : null };
            }
            try
            {
                return await step().ConfigureAwait(false);
            }
            catch (RateLimitedException refused)
            {
                refusal = refused;
                var pause = Seconds(refused.RetryAfter is > 0 ? refused.RetryAfter.Value : LimitPause);
                gate.Hold(pause > _o.RetryDelay ? pause : _o.RetryDelay);
                onProgress?.Invoke(new Progress(0, "rate_limited", refused.Text, null, task));
            }
        }
    }

    /// <summary>Общая пауза череды после отказа по пределу: пока срок сервера не вышел, новые файлы не берутся и шаги ждут.</summary>
    private sealed class Gate(CancellationToken stop)
    {
        private readonly object _lock = new();
        private DateTime _until = DateTime.MinValue;

        public TimeSpan Left
        {
            get
            {
                lock (_lock)
                {
                    var left = _until - DateTime.UtcNow;
                    return left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
            }
        }

        public void Hold(TimeSpan pause)
        {
            lock (_lock)
            {
                var next = DateTime.UtcNow + pause;
                if (next > _until)
                {
                    _until = next;
                }
            }
        }

        /// <summary>Ждёт конца паузы. false - ожидание прервано остановкой череды.</summary>
        public async Task<bool> Wait()
        {
            while (Left is var left && left > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(left, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
            return true;
        }
    }

    private sealed class Watch(string task, Action<Progress>? callback)
    {
        private Progress? _last;

        public int Percent => _last?.Percent ?? 0;

        public void OfStatus(TaskInfo current) =>
            Emit(current.State == "done" ? 100 : current.Progress, current.State, current.StatusText, current.State == "waiting" ? current.QueuePosition : null);

        public void Emit(int percent, string state, string? text, int? position)
        {
            var next = new Progress(percent, state, text, position, task);
            var previous = _last;
            _last = next;
            if (callback is not null && next != previous)
            {
                callback(next);
            }
        }
    }
}
