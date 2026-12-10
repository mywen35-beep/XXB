using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using NUnit.Framework;
using XXB.Desktop.Updates;

[TestFixture, Category("Unit")]
public sealed class UpdateServiceTests
{
    private static readonly byte[] PackageBytes = [1, 2, 3];
    private string root = null!;

    [SetUp]
    public void SetUp()
    {
        root = Directory.CreateDirectory(
            Path.Combine(AppContext.BaseDirectory, $"update-test-{Guid.NewGuid():N}")).FullName;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    [Test]
    public void PortableRootAcceptsTrailingSeparator()
    {
        var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        File.WriteAllText(Path.Combine(app, ".xxb-portable"), "");

        Assert.That(UpdateService.GetPortableRoot(app + Path.DirectorySeparatorChar), Is.EqualTo(root));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task IncrementalUpdateUsesOnlyTheMatchingDelta(bool gitCodeHasDelta)
    {
        using var handler = new DownloadHandler(uri =>
            uri.Host == "gitcode.com" ? new(HttpStatusCode.NotFound) : PackageResponse());
        using var client = new HttpClient(handler);
        var service = new UpdateService(root, "unused", new Version(1, 2, 1), client);

        var downloaded = await service.DownloadAsync(Release(gitCodeHasDelta, gitHubHasDelta: true));

        var expected = gitCodeHasDelta
            ? new[] { "https://gitcode.com/delta.zip", "https://github.com/delta.zip" }
            : ["https://github.com/delta.zip"];
        Assert.That(handler.Requests, Is.EqualTo(expected));
        Assert.That(File.ReadAllBytes(downloaded.PackagePath), Is.EqualTo(PackageBytes));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(downloaded.PackagePath)!), Has.Length.EqualTo(1));
    }

    [Test]
    public void MissingDeltaDoesNotDownloadFullPackage()
    {
        using var handler = new DownloadHandler(_ => PackageResponse());
        using var client = new HttpClient(handler);
        var service = new UpdateService(root, "unused", new Version(1, 2, 1), client);

        Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(Release(false, false)));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public async Task FullPackageIsSavedWithAClosedFileHandle()
    {
        using var handler = new DownloadHandler(_ => PackageResponse());
        using var client = new HttpClient(handler);
        var service = new UpdateService(root, "unused", new Version(1, 2, 1), client);

        var downloaded = await service.DownloadPortablePackageAsync(Release(true, true));

        Assert.That(handler.Requests, Is.EqualTo(new[] { "https://gitcode.com/full.zip" }));
        Assert.That(downloaded.PackagePath, Is.EqualTo(Path.Combine(root, "full.zip")));
        Assert.That(File.ReadAllBytes(downloaded.PackagePath), Is.EqualTo(PackageBytes));
    }

    [Test]
    public void LocalRenameFailureDoesNotSwitchMirrors()
    {
        using var handler = new DownloadHandler(_ => PackageResponse());
        using var client = new HttpClient(handler);
        var service = new UpdateService(root, "unused", new Version(1, 2, 1), client);
        var destination = Path.Combine(root, "full.zip");
        var progress = new DownloadProgress(_ => File.WriteAllText(destination, "existing"));

        var error = Assert.ThrowsAsync<UpdateService.LocalSaveException>(
            () => service.DownloadPortablePackageAsync(Release(true, true), progress));

        Assert.That(error!.Message, Does.Contain(destination));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(File.ReadAllText(destination), Is.EqualTo("existing"));
        Assert.That(Directory.GetFiles(root, "*.download"), Is.Empty);
    }

    private static UpdateService.AvailableUpdate Release(bool gitCodeHasDelta, bool gitHubHasDelta) =>
        new("1.2.2", Assets("gitcode.com", gitCodeHasDelta), Assets("github.com", gitHubHasDelta), null);

    private static UpdateService.UpdateAssets Assets(string host, bool hasDelta) =>
        new(Asset(host, "full.zip"), hasDelta ? Asset(host, "delta.zip") : null);

    private static UpdateService.UpdateAsset Asset(string host, string name) => new()
    {
        Name = name,
        Url = $"https://{host}/{name}",
        Sha256 = Convert.ToHexString(SHA256.HashData(PackageBytes)),
        SizeBytes = PackageBytes.Length
    };

    private static HttpResponseMessage PackageResponse() =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(PackageBytes) };

    private sealed class DownloadHandler(Func<Uri, HttpResponseMessage> handle) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(handle(request.RequestUri));
        }
    }

    private sealed class DownloadProgress(Action<UpdateService.UpdateDownloadProgress> report)
        : IProgress<UpdateService.UpdateDownloadProgress>
    {
        public void Report(UpdateService.UpdateDownloadProgress value) => report(value);
    }
}
