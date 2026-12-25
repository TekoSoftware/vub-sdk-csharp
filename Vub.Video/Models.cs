// Ответы API видом, удобным для кода. Поля - как в контракте публичного API.

using System.Text.Json.Nodes;

namespace Vub.Video;

/// <summary>Ход задания для функции обратной связи: процент 0-100, состояние, текст шага, место в очереди (у waiting).</summary>
public sealed record Progress(int Percent, string State, string? Text, int? QueuePosition, string TaskId);

public sealed record Upload(string Id, string State, string? ExpiresAt);

public sealed record Quote(double Price, double Reserve, double Balance, double? Remaining, bool Enough);

/// <summary>Ответ на «файл на месте»: queued или waiting (ждёт свободного потока в очереди, повторять не нужно).</summary>
public sealed record Confirmation(string Id, string State, double Price, double Balance, int? QueuePosition);

public sealed record TaskInfo(
    string Id,
    string State,
    int Progress,
    string? StatusText,
    int? QueuePosition,
    int QueueAhead,
    double? Price,
    double? Spent,
    string? FileName,
    string? Url,
    string? UrlExpiresAt,
    string? ExpiresAt,
    string? ReasonCode,
    string? ReasonText,
    double? RetryAfter)
{
    internal static TaskInfo Of(JsonNode d) => new(
        (string)d["task"]!, (string)d["state"]!, (int?)d["progress"] ?? 0, (string?)d["status_text"],
        (int?)d["queue_position"], (int?)d["queue_ahead"] ?? 0, (double?)d["price"], (double?)d["spent"],
        (string?)d["file_name"], (string?)d["url"], (string?)d["url_expires_at"], (string?)d["expires_at"],
        (string?)d["reason"]?["code"], (string?)d["reason"]?["text"], (double?)d["retry_after"]);
}

/// <summary>Проект аккаунта: Number передаётся в свойстве Project настроек, Name - название проекта.</summary>
public sealed record ProjectInfo(int Number, string Name);

public sealed record Balance(double Amount, double? Remaining);

public sealed record Cancelled(string Id, string State, double Refunded, double Balance);

/// <summary>Результат отмены одного задания пачкой: Error - код отказа (например not_found) или null.</summary>
public sealed record CancelItem(string Id, string? State, double Refunded, string? Error);

/// <summary>Итог одного файла из CreateManyAsync: готовое задание Result или ошибка Error.</summary>
public sealed record Outcome(string File, TaskInfo? Result, VubException? Error);

/// <summary>Необязательные параметры создания видео.</summary>
public sealed class CreateOptions
{
    /// <summary>Файлы настроек «из запроса»: { ["watermark"] = "wm.png" }.</summary>
    public IReadOnlyDictionary<string, string>? Files { get; init; }
    /// <summary>Номер проекта вместо проекта клиента.</summary>
    public int? Project { get; init; }
    public Action<Progress>? OnProgress { get; init; }
    /// <summary>Свой срок ожидания готовности; null - без предела.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>Настройки клиента. Key не указан - переменная окружения VUB_KEY.</summary>
public sealed class VubOptions
{
    public string? Key { get; init; }
    public int Project { get; init; }
    /// <summary>Адрес API; по умолчанию боевой или переменная VUB_API_URL.</summary>
    public string? BaseUrl { get; init; }
    /// <summary>Пауза между запросами хода; null - срок, который называет сервер.</summary>
    public TimeSpan? PollInterval { get; init; }
    /// <summary>Нижняя граница паузы между запросами хода: null - 2 секунды (сервер отвечает ошибкой rate_limited на более частый опрос одного задания). Меньшее значение нужно только проверкам библиотеки.</summary>
    public TimeSpan? MinPollInterval { get; init; }
    /// <summary>Повтор при обрыве связи: паузы RetryDelay, 2x, 4x... до 32x; MaxAttempts попыток (по умолчанию 10).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxAttempts { get; init; } = 10;
    /// <summary>Сколько раз запрос уходит при ответе «сервер занят» (по умолчанию 4).</summary>
    public int BusyAttempts { get; init; } = 4;
    /// <summary>После credit_timeout библиотека сама ждёт срок сервера и повторяет запрос адреса.</summary>
    public bool WaitCreditTimeout { get; init; }
    public HttpClient? Http { get; init; }
}
