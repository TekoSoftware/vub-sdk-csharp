// Ошибки библиотеки: у каждой есть текст, код сервера и Kind - одно и то же имя во всех пяти языках.

namespace Vub.Video;

/// <summary>Основа всех ошибок. Kind - вид ошибки; Code - код сервера; Text - текст сервера.</summary>
public class VubException : Exception
{
    public VubException(string text, string code = "", int? status = null, string? field = null, double? retryAfter = null, string? taskId = null)
        : base(code.Length > 0 ? $"{code}: {text}" : text)
    {
        Text = text;
        Code = code;
        Status = status;
        Field = field;
        RetryAfter = retryAfter;
        TaskId = taskId;
    }

    public virtual string Kind => "request_failed";
    /// <summary>Идентификатор запроса от сервера: его называют поддержке вместе с номером задания.</summary>
    public string? RequestId { get; set; }
    public override string Message => RequestId is { Length: > 0 } ? $"{base.Message} (request_id: {RequestId})" : base.Message;
    public string Text { get; }
    public string Code { get; }
    public int? Status { get; }
    public string? Field { get; }
    /// <summary>Срок до новой попытки в секундах.</summary>
    public double? RetryAfter { get; }
    /// <summary>Номер задания: есть у любой ошибки после его выдачи.</summary>
    public string? TaskId { get; internal set; }
    /// <summary>Отмена пачкой, оборванная ошибкой: результаты уже сделанных отмен.</summary>
    public IReadOnlyList<CancelItem> Items { get; internal set; } = [];
}

/// <summary>API-ключ не указан или сервер его не принял.</summary>
public class InvalidKeyException(string text, string code = "", int? status = null, string? field = null, double? retryAfter = null)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "invalid_key";
}

/// <summary>У API-ключа нет права на метод или доступ к API закрыт.</summary>
public class AccessDeniedException(string text, string code = "", int? status = null, string? field = null, double? retryAfter = null)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "access_denied";
}

/// <summary>
/// Не хватает кредитов: Price (цена по расчёту сервера; резерв равен цене), Reserve (всегда пусто: резерва по
/// размеру файла нет), Balance, RetryAfter, LiftedByTopUp. Файл удалён сервером.
/// </summary>
public class InsufficientCreditsException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "insufficient_credits";
    public double? Price { get; init; }
    public double? Reserve { get; init; }
    public double? Balance { get; init; }
    public double? Remaining { get; init; }
    public bool LiftedByTopUp { get; init; } = true;
}

/// <summary>Суточный предел API-ключа исчерпан (Remaining); пополнение не помогает.</summary>
public class DailyLimitException(string text, string code, int? status, string? field, double? retryAfter)
    : InsufficientCreditsException(text, code, status, field, retryAfter)
{
    public override string Kind => "key_daily_limit";
}

/// <summary>Выдача адресов остановлена после отказа по кредитам; RetryAfter - срок, пополнение снимает его.</summary>
public class CreditTimeoutException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "credit_timeout";
    public bool LiftedByTopUp { get; init; } = true;
}

public class TooManyCancelsException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "too_many_cancels";
}

/// <summary>Серия быстрых отмен: новые подтверждения ждут RetryAfter; отмена остаётся доступной.</summary>
public class CancelTimeoutException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "cancel_timeout";
}

/// <summary>Сервер занят и после повторов: повторить через RetryAfter.</summary>
public class BusyException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "busy";
}

public class RateLimitedException(string text, string code, int? status, string? field, double? retryAfter)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "rate_limited";
}

/// <summary>Файл не принят (слишком большой, не видео, не загружен): Code и Field называют причину.</summary>
public class FileRejectedException(string text, string code, int? status = null, string? field = null, double? retryAfter = null)
    : VubException(text, code, status, field, retryAfter)
{
    public override string Kind => "file_rejected";
}

/// <summary>Задание закончилось без видео: State - failed, cancelled или expired.</summary>
public class TaskFailedException(string text, string code, string state, string taskId)
    : VubException(text, code, null, null, null, taskId)
{
    public override string Kind => "task_failed";
    public string State { get; } = state;
}

/// <summary>Нет связи после всех повторов; повтор безопасен: второго списания не будет.</summary>
public class ConnectionLostException(string text, string code = "network")
    : VubException(text, code)
{
    public override string Kind => "connection_lost";
}

/// <summary>Срок ожидания, заданный человеком, вышел; задание продолжается: client.WaitAsync(task) дождётся его дальше.</summary>
public class WaitTimeoutException(string text, string taskId)
    : VubException(text, "wait_timeout", null, null, null, taskId)
{
    public override string Kind => "wait_timeout";
}
