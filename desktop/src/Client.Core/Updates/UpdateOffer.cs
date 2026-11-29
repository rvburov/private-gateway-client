namespace PrivateGateway.Client.Core.Updates;

/// <summary>
/// Что служба ответила окну об обновлении: состояние, а если есть новее — версия, главное из заметок и страница
/// заметок из манифеста; когда проверяла.
/// </summary>
public sealed record UpdateOffer(UpdateState State, DateTimeOffset Checked, string? Version = null, IReadOnlyList<string>? Highlights = null, Uri? Notes = null)
{
    /// <summary>
    /// Служба поставит его сама: MSI, .deb, .rpm или DMG установленной программы, и сайт дал ссылку на этот файл; нет — скачать на
    /// сайте.
    /// </summary>
    public bool Installable { get; init; }

    /// <summary>
    /// Прежняя версия, на которую служба откатит сама (стояла до этой, ее выпуск подписан и в нем есть файл этой
    /// установки); null — откатиться не на что.
    /// </summary>
    public string? Rollback { get; init; }

    /// <summary>
    /// После этого обновления можно будет вернуться на нынешнюю версию (ее выпуск подписан, файл этой установки в нем
    /// есть) — «можно откатить на 0.1.0» на карточке; null — обещать нечего.
    /// </summary>
    public string? ReturnTo { get; init; }

    /// <summary>Найденный выпуск из подписанного манифеста.</summary>
    public static UpdateOffer Found(UpdateManifest manifest, DateTimeOffset checkedAt)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return new UpdateOffer(UpdateState.Available, checkedAt, manifest.Version, manifest.Highlights, manifest.Notes);
    }
}

/// <summary>
/// Ход загрузки обновления службой: сколько получено из скольких; последнее — готово (файл сверен с манифестом) или
/// отказ с причиной.
/// </summary>
public sealed record UpdateProgress(long Received, long Total, bool Ready = false, string? Error = null)
{
    public bool Failed => Error is not null;

    /// <summary>Передача, ожидание следующей попытки или проверка полностью полученного файла.</summary>
    public UpdateTransferPhase Phase { get; init; }

    /// <summary>Скачанная часть сохранена, можно продолжить со свежим билетом.</summary>
    public bool Retryable { get; init; }
}

/// <summary>Этап передачи файла. Нулевое значение совместимо с прежней службой.</summary>
public enum UpdateTransferPhase
{
    Downloading,
    Waiting,
    Verifying,
}

/// <summary>Ранее начатая пользователем загрузка, восстановленная службой из подписанного манифеста и локального файла.</summary>
public sealed record PendingUpdate(UpdateOffer Offer, UpdateProgress Progress);
