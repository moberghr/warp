namespace Warp.Core.Webhooks;

// The characters a delivery puts on the wire as header text: the custom headers and the event id (sent as webhook-id when
// signed). Checked when the delivery is sent, where the caller gets the error, because the attempt adds headers without
// the HTTP stack's own checks (a host's header must reach the receiver as given).
internal static class WebhookHeaderText
{
    // RFC 9110 §5.6.2 token characters besides letters and digits.
    private const string TokenSymbols = "!#$%&'*+-.^_`|~";

    public static bool IsValidName(string? name)
        => !string.IsNullOrEmpty(name)
            && name.All(x => char.IsAsciiLetterOrDigit(x) || TokenSymbols.Contains(x, StringComparison.Ordinal));

    // One line of field text: no control character except a horizontal tab (RFC 9110 §5.5). Null is an empty value.
    public static bool IsValidValue(string? value)
        => value is null || !value.Any(x => x != '\t' && char.IsControl(x));
}
