using System.Text;

namespace TaskFlow.Worker.Services;

public sealed record SmsPricingProfile(
    string ProfileVersion,
    int Gsm7SingleLimit,
    int Gsm7MultiLimit,
    int Ucs2SingleLimit,
    int Ucs2MultiLimit,
    string Gsm7ExtensionCharacters);

public sealed record SmsPriceSnapshot(
    string Encoding,
    int CharacterCount,
    int EncodedUnitCount,
    int SegmentCount,
    long PricePerSegmentToman,
    long TenantChargeToman,
    string PricingVersion,
    string PricingProfileVersion);

public static class SmsPricingCalculator
{
    // GSM 03.38 default alphabet. Extension-table characters are counted as two septets.
    private const string Gsm7Basic =
        "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

    public static string DetectEncoding(string message, string extensionCharacters = "^{}\\[~]|€")
    {
        var basic = ToRuneSet(Gsm7Basic);
        var extension = ToRuneSet(extensionCharacters);
        extension.Add('\f');
        foreach (var rune in message.EnumerateRunes())
            if (!basic.Contains(rune.Value) && !extension.Contains(rune.Value))
                return "UCS2";
        return "GSM7";
    }

    private static HashSet<int> ToRuneSet(string value)
    {
        var result = new HashSet<int>();
        foreach (var rune in value.EnumerateRunes()) result.Add(rune.Value);
        return result;
    }

    public static SmsPriceSnapshot Calculate(
        string message,
        SmsPricingProfile profile,
        string pricingVersion,
        long pricePerSegmentToman)
    {
        if (string.IsNullOrEmpty(message))
            throw new ArgumentException("SMS message cannot be empty.", nameof(message));
        if (pricePerSegmentToman < 0)
            throw new ArgumentOutOfRangeException(nameof(pricePerSegmentToman));

        var runeCount = 0;
        var gsmUnits = 0;
        var isGsm7 = true;
        var basic = ToRuneSet(Gsm7Basic);
        var extension = ToRuneSet(profile.Gsm7ExtensionCharacters);
        extension.Add('\f');

        foreach (var rune in message.EnumerateRunes())
        {
            runeCount++;
            if (!isGsm7)
                continue;

            if (basic.Contains(rune.Value))
                gsmUnits++;
            else if (extension.Contains(rune.Value))
                gsmUnits += 2;
            else
                isGsm7 = false;
        }

        var encoding = isGsm7 ? "GSM7" : "UCS2";
        var encodedUnits = isGsm7 ? gsmUnits : message.Length;
        var singleLimit = isGsm7 ? profile.Gsm7SingleLimit : profile.Ucs2SingleLimit;
        var multiLimit = isGsm7 ? profile.Gsm7MultiLimit : profile.Ucs2MultiLimit;
        if (singleLimit <= 0 || multiLimit <= 0)
            throw new InvalidOperationException("SMS segmentation limits are not configured.");

        var segments = encodedUnits <= singleLimit
            ? 1
            : checked((encodedUnits + multiLimit - 1) / multiLimit);
        var total = checked((long)segments * pricePerSegmentToman);

        return new SmsPriceSnapshot(
            encoding,
            runeCount,
            encodedUnits,
            segments,
            pricePerSegmentToman,
            total,
            pricingVersion,
            profile.ProfileVersion);
    }
}
