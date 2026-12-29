using System.Net;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class Zapret2YoutubeLandingPageClassifierTests
{
    private static readonly Uri YoutubeUri = new("https://www.youtube.com/");

    [Fact]
    public void Inspect_AcceptsPlayerPage_WhenCaptchaWordAppearsOnlyAsIncidentalMarkup()
    {
        const string html = """
            <html>
              <head><title>YouTube</title></head>
              <body>
                <script>
                  ytcfg.set({"INNERTUBE_API_KEY":"test-key","INNERTUBE_CLIENT_VERSION":"1.20261229.00.00"});
                  window.ytInitialData = {};
                  // captcha widget may be initialized lazily by the page bundle.
                  const marker = "captcha";
                </script>
              </body>
            </html>
            """;

        var result = YoutubeLandingPageClassifier.Inspect(html, HttpStatusCode.OK, YoutubeUri);

        Assert.True(result.IsAccepted);
        Assert.True(result.HasPlayerSignature);
        Assert.True(result.HasApiKey);
        Assert.True(result.HasClientVersion);
        Assert.True(result.HasCaptchaKeyword);
        Assert.False(result.IsCaptchaChallenge);
        Assert.Null(result.FailureReason);
    }

    [Fact]
    public void Inspect_RejectsExplicitUnusualTrafficChallenge()
    {
        const string html = """
            <html>
              <head><title>Sorry</title></head>
              <body>
                <p>Our systems have detected unusual traffic from your computer network.</p>
                <p>To continue, please type the characters you see below.</p>
              </body>
            </html>
            """;

        var result = YoutubeLandingPageClassifier.Inspect(html, HttpStatusCode.OK, YoutubeUri);

        Assert.False(result.IsAccepted);
        Assert.True(result.IsCaptchaChallenge);
        Assert.Equal("YouTubeChallenge", result.FailureStage);
        Assert.Contains("explicitChallenge=True", result.FailureReason);
    }

    [Fact]
    public void Inspect_RejectsConsentRedirect()
    {
        const string html = "<html><title>Before you continue to YouTube</title><body>Consent</body></html>";

        var result = YoutubeLandingPageClassifier.Inspect(
            html,
            HttpStatusCode.OK,
            new Uri("https://consent.google.com/m"));

        Assert.False(result.IsAccepted);
        Assert.True(result.IsConsentPage);
        Assert.Equal("YouTubeConsent", result.FailureStage);
    }

    [Fact]
    public void Inspect_DoesNotCallGenericCaptchaWordAnExplicitChallenge()
    {
        const string html = """
            <html><body>
              <script>const captchaEndpoint = "/captcha/refresh";</script>
              <p>Some page without the YouTube player configuration.</p>
            </body></html>
            """;

        var result = YoutubeLandingPageClassifier.Inspect(html, HttpStatusCode.OK, YoutubeUri);

        Assert.False(result.IsAccepted);
        Assert.True(result.HasCaptchaKeyword);
        Assert.False(result.IsCaptchaChallenge);
        Assert.Equal("YouTubePageSignature", result.FailureStage);
        Assert.DoesNotContain("вернул CAPTCHA", result.FailureReason);
    }

    [Fact]
    public void Inspect_RejectsNonSuccessHttpStatusEvenWhenPlayerConfigExists()
    {
        const string html = """
            <html>
              <script>
                ytcfg.set({"INNERTUBE_API_KEY":"test-key","INNERTUBE_CLIENT_VERSION":"1.0"});
                window.ytInitialData = {};
              </script>
            </html>
            """;

        var result = YoutubeLandingPageClassifier.Inspect(html, HttpStatusCode.Forbidden, YoutubeUri);

        Assert.False(result.IsAccepted);
        Assert.Equal("YouTubePageHttp", result.FailureStage);
    }

    [Fact]
    public void Inspect_ReportsWhichPlayerConfigurationFieldIsMissing()
    {
        const string html = """
            <html>
              <script>
                ytcfg.set({"INNERTUBE_API_KEY":"test-key"});
                window.ytInitialData = {};
              </script>
            </html>
            """;

        var result = YoutubeLandingPageClassifier.Inspect(html, HttpStatusCode.OK, YoutubeUri);

        Assert.False(result.IsAccepted);
        Assert.True(result.HasPlayerSignature);
        Assert.True(result.HasApiKey);
        Assert.False(result.HasClientVersion);
        Assert.Equal("YouTubeInnertubeClientVersion", result.FailureStage);
    }
}
