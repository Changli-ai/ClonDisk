using System.Net;
using Cloner.Core.Updates;

namespace Cloner.Core.Tests.Updates;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("v0.1.7", "0.1.7")]
    [InlineData("0.2.0", "0.2.0")]
    [InlineData("V1.0", "1.0.0")]
    public void TagsAreReadAsVersions(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), UpdateCheck.ParseTag(tag));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v0.2.0-beta")]
    [InlineData("v0.2.0+abc")]
    public void OtherTagsAreNotVersions(string? tag) => Assert.Null(UpdateCheck.ParseTag(tag));

    [Theory]
    [InlineData("https://github.com/Changli-ai/ClonDisk/releases/tag/v0.1.6", "v0.1.6")]
    [InlineData("/Changli-ai/ClonDisk/releases/tag/v0.2.0/", "v0.2.0")]
    [InlineData("https://github.com/Changli-ai/ClonDisk/releases", null)]
    [InlineData("https://github.com/Changli-ai/ClonDisk/releases/tag/", null)]
    public void TagComesFromTheRedirect(string location, string? expected) =>
        Assert.Equal(expected, UpdateCheck.TagFromLocation(new Uri(location, UriKind.RelativeOrAbsolute)));

    [Theory]
    [InlineData("0.1.7", "0.1.6", true)]
    [InlineData("0.2.0", "0.1.9", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.1.6", "0.1.6", false)]
    [InlineData("0.1.5", "0.1.6", false)]
    [InlineData("0.1.6.0", "0.1.6.9", false)]
    public void OnlyANewerVersionIsAnUpdate(string latest, string current, bool newer) =>
        Assert.Equal(newer, UpdateCheck.IsNewer(Version.Parse(latest), Version.Parse(current)));

    [Fact]
    public void TheDownloadIsTheZipOfThatVersion()
    {
        var info = UpdateCheck.Describe("v0.1.7", new Version(0, 1, 7));

        Assert.Equal("https://github.com/Changli-ai/ClonDisk/releases/download/v0.1.7/ClonDisk-win-x64.zip", info.DownloadUrl.AbsoluteUri);
        Assert.Equal("https://github.com/Changli-ai/ClonDisk/releases/tag/v0.1.7", info.ReleaseUrl.AbsoluteUri);
    }

    [Fact]
    public async Task TheCheckerFollowsOnlyTheRedirectToTheLatestRelease()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://github.com/Changli-ai/ClonDisk/releases/tag/v0.1.7");
            return response;
        });
        using var checker = new GitHubUpdateChecker(handler);

        var info = await checker.GetLatestAsync(CancellationToken.None);

        Assert.Equal(new Version(0, 1, 7), info.Version);
        Assert.Equal("v0.1.7", info.Tag);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal(UpdateCheck.LatestRelease, request.RequestUri);
        Assert.Null(request.Content);
        Assert.Equal("ClonDisk", Assert.Single(request.Headers.UserAgent).Product!.Name);
    }

    [Fact]
    public async Task AnUnexpectedAnswerIsReportedInSpanish()
    {
        using var checker = new GitHubUpdateChecker(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        var error = await Assert.ThrowsAsync<UpdateCheckException>(() => checker.GetLatestAsync(CancellationToken.None));

        Assert.Contains("código 200", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoConnectionIsReportedInSpanish()
    {
        using var checker = new GitHubUpdateChecker(new FakeHandler(_ => throw new HttpRequestException("sin red")));

        var error = await Assert.ThrowsAsync<UpdateCheckException>(() => checker.GetLatestAsync(CancellationToken.None));

        Assert.Contains("conexión a internet", error.Message, StringComparison.Ordinal);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}
