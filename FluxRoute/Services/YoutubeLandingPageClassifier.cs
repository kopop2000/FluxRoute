using System.Net;
using System.Text.RegularExpressions;

namespace FluxRoute.Services;

/// <summary>
/// Classifies the YouTube landing-page response without treating every incidental
/// occurrence of the word "captcha" as an active challenge.
/// </summary>
public sealed record YoutubeLandingPageInspection(
    bool IsAccepted,
    bool IsCaptchaChallenge,
    bool IsConsentPage,
    bool HasPlayerSignature,
    bool HasApiKey,
    bool HasClientVersion,
    bool HasCaptchaKeyword,
    string? Title,
    string FailureStage,
    string? FailureReason);

public static class YoutubeLandingPageClassifier
{
    private static readonly string[] ExplicitChallengePhrases =
    [
        "our systems have detected unusual traffic",
        "unusual traffic from your computer network",
        "automated queries",
        "verify you are human",
        "verify you're human",
        "to continue, please type the characters you see below",
        "type the characters you see below"
    ];

    public static YoutubeLandingPageInspection Inspect(
        string html,
        HttpStatusCode statusCode,
        Uri? finalUri)
    {
        ArgumentNullException.ThrowIfNull(html);

        var decodedHtml = WebUtility.HtmlDecode(html);
        var hasPlayerSignature =
            decodedHtml.Contains("ytcfg.set", StringComparison.OrdinalIgnoreCase)
            || decodedHtml.Contains("ytInitialData", StringComparison.OrdinalIgnoreCase);
        var hasApiKey = HasNonEmptyStringProperty(decodedHtml, "INNERTUBE_API_KEY");
        var hasClientVersion = HasNonEmptyStringProperty(decodedHtml, "INNERTUBE_CLIENT_VERSION");
        var hasPlayerConfiguration = hasPlayerSignature && hasApiKey && hasClientVersion;
        var hasCaptchaKeyword = decodedHtml.Contains("captcha", StringComparison.OrdinalIgnoreCase);
        var title = ExtractTitle(decodedHtml);

        var normalizedText = Regex.Replace(decodedHtml, "<[^>]+>", " ");
        normalizedText = Regex.Replace(normalizedText, @"\s+", " ").Trim();

        var hasExplicitChallengeText = ExplicitChallengePhrases.Any(phrase =>
            normalizedText.Contains(phrase, StringComparison.OrdinalIgnoreCase));
        var hasChallengeMarkup =
            decodedHtml.Contains("captcha-form", StringComparison.OrdinalIgnoreCase)
            || decodedHtml.Contains("g-recaptcha-response", StringComparison.OrdinalIgnoreCase);

        var isCaptchaChallenge = hasExplicitChallengeText
            || (hasChallengeMarkup && !hasPlayerConfiguration);

        var isConsentHost = string.Equals(
            finalUri?.Host,
            "consent.google.com",
            StringComparison.OrdinalIgnoreCase);
        var isConsentPage = isConsentHost
            || (!hasPlayerConfiguration
                && normalizedText.Contains("before you continue to youtube", StringComparison.OrdinalIgnoreCase));

        var validStatus = statusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent;
        var isAccepted = validStatus
            && hasPlayerConfiguration
            && !isCaptchaChallenge
            && !isConsentPage;

        var failureStage = !validStatus
            ? "YouTubePageHttp"
            : isConsentPage
                ? "YouTubeConsent"
                : isCaptchaChallenge
                    ? "YouTubeChallenge"
                    : !hasPlayerSignature
                        ? "YouTubePageSignature"
                        : !hasApiKey
                            ? "YouTubeInnertubeApiKey"
                            : !hasClientVersion
                                ? "YouTubeInnertubeClientVersion"
                                : "YouTubePageValidation";

        var finalHost = finalUri?.Host ?? "(unknown)";
        var failureReason = isAccepted
            ? null
            : $"Страница YouTube не прошла проверку: {(int)statusCode}; stage={failureStage}; " +
              $"finalHost={finalHost}; playerSignature={hasPlayerSignature}; " +
              $"apiKey={hasApiKey}; clientVersion={hasClientVersion}; " +
              $"captchaKeyword={hasCaptchaKeyword}; explicitChallenge={isCaptchaChallenge}; " +
              $"title='{Limit(title, 120)}'.";

        return new YoutubeLandingPageInspection(
            isAccepted,
            isCaptchaChallenge,
            isConsentPage,
            hasPlayerSignature,
            hasApiKey,
            hasClientVersion,
            hasCaptchaKeyword,
            title,
            failureStage,
            failureReason);
    }

    private static bool HasNonEmptyStringProperty(string html, string propertyName)
    {
        var pattern = $"[\"']{Regex.Escape(propertyName)}[\"']\\s*:\\s*[\"']([^\"']+)[\"']";
        return Regex.Match(html, pattern, RegexOptions.CultureInvariant).Success;
    }

    private static string? ExtractTitle(string html)
    {
        var match = Regex.Match(
            html,
            "<title\\b[^>]*>(?<title>.*?)</title>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        if (!match.Success)
            return null;

        var title = Regex.Replace(match.Groups["title"].Value, @"\s+", " ").Trim();
        return title.Length <= 200 ? title : title[..200];
    }

    private static string Limit(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "(none)";

        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength] + "…";
    }
}
