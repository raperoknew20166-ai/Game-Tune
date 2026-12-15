namespace GameTune.App;

// Способы поддержки автора. Способ без ссылки и без адреса для копирования не показывается.
// Ссылки — только https: приложение открывает их в браузере и само платежи не принимает.
// Copy — то, что пользователь копирует и вставляет сам (почта PayPal, адрес криптокошелька).
// NoticeKey — подсказка внизу окна после копирования; ButtonKey — надпись на кнопке;
// Qr — QR-код адреса в Assets (сгенерирован из адреса и проверен обратным распознаванием).
internal static class SupportLinks
{
    internal sealed record Method(string NameKey, string DetailKey, string Url, string Copy = "",
        string NoticeKey = "SupportCopied", string ButtonKey = "SupportOpen", string Qr = "");

    internal static readonly Method[] All =
    [
        new("SupportDiaka", "SupportDiakaText", "https://top-hipe.diaka.ua/donate"),
        new("SupportMono", "SupportMonoText", ""),           // https://send.monobank.ua/jar/…
        new("SupportDonatello", "SupportDonatelloText", ""), // https://donatello.to/…
        // PayPal для Украины принимает только переводы «друзьям и семье» по почте: ссылки PayPal.me
        // и страницы пожертвований для украинских аккаунтов недоступны. Кнопка копирует почту
        // и открывает страницу «Отправить» (после входа PayPal возвращает именно туда).
        new("SupportPayPal", "SupportPayPalText", "https://www.paypal.com/myaccount/transfer/homepage/pay", Copy: "raperoknew20166@gmail.com"),
        // Криптовалюта: только публичный адрес для получения. Сеть в названии обязательна —
        // перевод в другой сети теряется.
        new("SupportTron", "SupportTronText", "", Copy: "TSKvfmh4CXXrmTSfaJQqEcxAGXNRDinqu2",
            NoticeKey: "SupportTronCopied", ButtonKey: "SupportCopyAddress", Qr: "qr-tron.png"),
        new("SupportEth", "SupportEthText", "", Copy: "0x1FfA1F91A44c4B8eECC0C61B74C3659B671F4db7",
            NoticeKey: "SupportEthCopied", ButtonKey: "SupportCopyAddress", Qr: "qr-eth.png"),
        new("SupportBtc", "SupportBtcText", "", Copy: "bc1q5hrj2xfp8tv3m52qz2xh2c8ys9e8mt8ulas83g",
            NoticeKey: "SupportBtcCopied", ButtonKey: "SupportCopyAddress", Qr: "qr-btc.png"),
        new("SupportLtc", "SupportLtcText", "", Copy: "ltc1qpqe3rh2lnx05qgz6mxu2hyz3l5g0ahjmnzuecu",
            NoticeKey: "SupportLtcCopied", ButtonKey: "SupportCopyAddress", Qr: "qr-ltc.png"),
    ];

    internal static bool IsSafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    // Способ с полем Copy показывается только когда адрес заполнен (иначе кнопке нечего копировать).
    internal static IEnumerable<Method> Configured => All.Where(m =>
        m.Copy.Length > 0 || (IsSafeUrl(m.Url) && m.NameKey != "SupportPayPal"));
}
