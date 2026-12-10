using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XXB.Desktop.Updates;

internal sealed class UpdateService(
    string packageRoot, string updaterPath, Version currentVersion, HttpClient? downloadClient = null)
{
    private const string GitCodeApiRoot = "https://api.gitcode.com/api/v5/repos/MYWENT/XXB";
    private const string GitHubApiRoot = "https://api.github.com/repos/mywen35-beep/XXB";
    private const string LatestReleaseUrl = GitCodeApiRoot + "/releases/latest?type=latest";
    private const long MaximumDownloadBytes = 4L * 1024 * 1024 * 1024;
    private static readonly TimeSpan DownloadReadIdleTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient Client = CreateClient();
    private static readonly HttpClient ReleaseClient = CreateReleaseClient();
    private readonly string updateDirectory = Path.Combine(packageRoot, ".xxb-update");

    public string CurrentVersion { get; } = FormatVersion(currentVersion);

    public static UpdateService? CreateForPortableInstall()
    {
        if (GetPortableRoot(AppContext.BaseDirectory) is not { } packageRoot)
            return null;

        var updaterPath = Path.Combine(packageRoot, "XXB.Updater.exe");
        var currentVersion = Assembly.GetEntryAssembly()?.GetName().Version;
        return currentVersion is not null && File.Exists(updaterPath)
            ? new UpdateService(packageRoot, updaterPath, currentVersion)
            : null;
    }

    internal static string? GetPortableRoot(string baseDirectory)
    {
        var appDirectory = new DirectoryInfo(Path.GetFullPath(baseDirectory));
        return appDirectory.Name.Equals("app", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(appDirectory.FullName, ".xxb-portable"))
            ? appDirectory.Parent?.FullName
            : null;
    }

    public async Task<UpdateCheckResult> CheckAsync()
    {
        ReleaseCandidate? gitCode = null;
        Exception? gitCodeFailure = null;
        try
        {
            gitCode = await GetGitCodeCandidateAsync();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            gitCodeFailure = error;
        }

        if (gitCode is null)
        {
            try
            {
                var githubVersion = await GetLatestGitHubVersionAsync();
                var github = await GetGitHubCandidateAsync(githubVersion);
                if (github.Version <= ParseVersion(CurrentVersion))
                    return new UpdateCheckResult(CurrentVersion, null, null, "GitCode 主线路暂不可用，GitHub 未发现更新。");

                return new UpdateCheckResult(CurrentVersion,
                    new AvailableUpdate(FormatVersion(github.Version), null, github.Assets,
                        github.ReleaseNotes),
                    github.ReleaseNotes,
                    "GitCode 主线路暂不可用，已切换到 GitHub 备用线路。");
            }
            catch (Exception githubFailure) when (githubFailure is not OperationCanceledException)
            {
                throw new AggregateException("GitCode 和 GitHub 更新源都无法读取。", gitCodeFailure!, githubFailure);
            }
        }

        if (gitCode.Version <= ParseVersion(CurrentVersion))
            return new UpdateCheckResult(CurrentVersion, null, gitCode.ReleaseNotes, null);

        UpdateAssets? githubAssets = null;
        string? githubReleaseNotes = null;
        string? githubWarning = null;
        try
        {
            var github = await GetGitHubCandidateAsync(gitCode.Version);
            if (github.Version == gitCode.Version)
            {
                githubAssets = github.Assets;
                githubReleaseNotes = github.ReleaseNotes;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            githubWarning = $"GitHub 备用线路暂不可用：{error.Message}";
        }

        var releaseNotes = gitCode.ReleaseNotes ?? githubReleaseNotes;
        var update = new AvailableUpdate(FormatVersion(gitCode.Version), gitCode.Assets, githubAssets,
            releaseNotes);
        return new UpdateCheckResult(CurrentVersion, update, releaseNotes, githubWarning);
    }

    public async Task<DownloadedUpdate> DownloadAsync(
        AvailableUpdate update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        foreach (var source in Enum.GetValues<UpdateDownloadSource>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var assets = await GetDownloadAssetsAsync(update, source, cancellationToken);
                if (assets.Delta is not { } delta)
                {
                    failures.Add($"{GetSourceName(source)}：没有从 v{CurrentVersion} 到 v{update.Version} 的增量包。");
                    continue;
                }

                var path = Path.Combine(updateDirectory, $"{Guid.NewGuid():N}.zip");
                await DownloadAssetAsync(delta, path, source, progress, cancellationToken);
                return new DownloadedUpdate(path, delta.Sha256, update.Version);
            }
            catch (Exception error) when (IsSourceFailure(error, cancellationToken))
            {
                failures.Add($"{GetSourceName(source)}：{error.GetBaseException().Message}");
            }
        }

        throw new InvalidOperationException(
            $"增量更新不可用。可返回更新窗口，选择下载完整便携包。\n{string.Join(Environment.NewLine, failures)}");
    }

    public async Task<DownloadedPortablePackage> DownloadPortablePackageAsync(
        AvailableUpdate update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        foreach (var source in Enum.GetValues<UpdateDownloadSource>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var assets = await GetDownloadAssetsAsync(update, source, cancellationToken);
                var destination = GetUniquePortablePackagePath(assets.Full.Name);
                await DownloadAssetAsync(assets.Full, destination, source, progress, cancellationToken);
                return new DownloadedPortablePackage(destination, source);
            }
            catch (Exception error) when (IsSourceFailure(error, cancellationToken))
            {
                failures.Add($"{GetSourceName(source)}：{error.GetBaseException().Message}");
            }
        }

        throw new InvalidOperationException(
            $"GitCode 和 GitHub 都未能下载完整便携包。\n{string.Join(Environment.NewLine, failures)}");
    }

    private static bool IsSourceFailure(Exception error, CancellationToken cancellationToken) =>
        error is HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException ||
        error is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    public void StartUpdater(DownloadedUpdate update)
    {
        var packagePath = Path.GetFullPath(update.PackagePath);
        if (!packagePath.StartsWith(Path.GetFullPath(updateDirectory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包不在便携目录的更新暂存区中。");

        var startupToken = Guid.NewGuid().ToString("N");
        var startInfo = new ProcessStartInfo
        {
            FileName = updaterPath,
            WorkingDirectory = packageRoot,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        AddArgument(startInfo, "--root", packageRoot);
        AddArgument(startInfo, "--package", packagePath);
        AddArgument(startInfo, "--sha256", update.Sha256);
        AddArgument(startInfo, "--wait-pid", Environment.ProcessId.ToString());
        AddArgument(startInfo, "--current-version", CurrentVersion);
        AddArgument(startInfo, "--target-version", update.Version);
        AddArgument(startInfo, "--startup-token", startupToken);
        var updaterProcess = Process.Start(startInfo);
        if (updaterProcess is null)
            throw new InvalidOperationException("无法启动 XXB 更新器。");
        updaterProcess.Dispose();
    }

    internal static void SignalUpdatedStartup(string[] args, bool succeeded)
    {
        var tokenIndex = Array.IndexOf(args, "--update-startup-token");
        if (tokenIndex < 0 || tokenIndex + 1 >= args.Length ||
            !Guid.TryParseExact(args[tokenIndex + 1], "N", out _))
            return;

        if (GetPortableRoot(AppContext.BaseDirectory) is not { } packageRoot)
            return;

        var suffix = succeeded ? "ack" : "failed";
        var signalPath = Path.Combine(packageRoot, ".xxb-update", $"started-{args[tokenIndex + 1]}.{suffix}");
        using var signal = new FileStream(signalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    }

    private async Task<ReleaseCandidate> GetGitCodeCandidateAsync(
        CancellationToken cancellationToken = default)
    {
        using var response = await ReleaseClient.GetAsync(
            LatestReleaseUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1_048_576)
            throw new InvalidDataException("GitCode 发行信息超过允许大小。");

        await using var releaseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitCodeRelease>(releaseStream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("GitCode 最新发行信息为空。");
        if (!string.Equals(release.ReleaseStatus, "latest", StringComparison.OrdinalIgnoreCase) ||
            !TryParseReleaseTag(release.TagName, out var releaseVersion))
            throw new InvalidDataException("GitCode 最新发行信息中的状态或版本号无效。");

        var releaseNotes = GetReleaseNotes(release.Body, release.TagName, releaseVersion);
        if (releaseVersion <= ParseVersion(CurrentVersion))
            return new ReleaseCandidate(releaseVersion, null, releaseNotes);

        var manifestAssets = (release.Assets ?? [])
            .Where(asset => asset.Name.Equals("XXB-update.json", StringComparison.Ordinal))
            .ToArray();
        if (manifestAssets.Length != 1)
            throw new InvalidDataException("GitCode 最新发行缺少唯一的 XXB-update.json 附件。");

        var manifest = await DownloadManifestAsync(
            GetAssetDownloadUrl(releaseVersion, manifestAssets[0].Name), "GitCode", cancellationToken);
        var assets = CreateGitCodeAssets(manifest, releaseVersion);
        return new ReleaseCandidate(releaseVersion, assets, releaseNotes);
    }

    private async Task<Version> GetLatestGitHubVersionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await ReleaseClient.GetAsync(
            GitHubApiRoot + "/releases/latest", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1_048_576)
            throw new InvalidDataException("GitHub 最新发行信息超过允许大小。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("GitHub 最新发行信息为空。");
        if (release.Draft || release.Prerelease ||
            !TryParseReleaseTag(release.TagName, out var version))
            throw new InvalidDataException("GitHub 最新发行信息中的状态或版本号无效。");

        return version;
    }

    private async Task<ReleaseCandidate> GetGitHubCandidateAsync(
        Version expectedVersion,
        CancellationToken cancellationToken = default)
    {
        var tag = $"v{FormatVersion(expectedVersion)}";
        var releaseUrl = $"{GitHubApiRoot}/releases/tags/{Uri.EscapeDataString(tag)}";
        using var response = await ReleaseClient.GetAsync(
            releaseUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1_048_576)
            throw new InvalidDataException("GitHub 发行信息超过允许大小。");

        await using var releaseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(releaseStream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("GitHub 发行信息为空。");
        if (release.Draft || release.Prerelease ||
            !TryParseReleaseTag(release.TagName, out var releaseVersion) ||
            releaseVersion != expectedVersion)
            throw new InvalidDataException("GitHub 发行版本与待更新版本不一致。");

        var manifestAsset = FindUniqueGitHubAsset(release, "XXB-update.json", releaseVersion);
        var manifest = await DownloadManifestAsync(manifestAsset.Url, "GitHub", cancellationToken);
        var assets = CreateGitHubAssets(manifest, releaseVersion, release);
        return new ReleaseCandidate(releaseVersion, assets,
            GetReleaseNotes(release.Body, release.TagName, releaseVersion));
    }

    private static async Task<UpdateManifest> DownloadManifestAsync(
        string url,
        string source,
        CancellationToken cancellationToken = default)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1_048_576)
            throw new InvalidDataException($"{source} 更新清单超过允许大小。");

        await using var manifestStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<UpdateManifest>(
            manifestStream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException($"{source} 更新清单为空。");
    }

    private async Task<UpdateAssets> GetDownloadAssetsAsync(
        AvailableUpdate update,
        UpdateDownloadSource source,
        CancellationToken cancellationToken)
    {
        var available = source switch
        {
            UpdateDownloadSource.GitCode => update.GitCode,
            UpdateDownloadSource.GitHub => update.GitHub,
            _ => null
        };
        if (available is not null)
            return available;

        var expectedVersion = ParseVersion(update.Version);
        var candidate = source switch
        {
            UpdateDownloadSource.GitCode => await GetGitCodeCandidateAsync(cancellationToken),
            UpdateDownloadSource.GitHub => await GetGitHubCandidateAsync(expectedVersion, cancellationToken),
            _ => throw new InvalidOperationException("未知更新线路。")
        };
        if (candidate.Version != expectedVersion || candidate.Assets is null)
            throw new InvalidDataException($"{GetSourceName(source)}没有版本 {update.Version} 的更新资源。");

        return candidate.Assets;
    }

    private UpdateAssets CreateGitCodeAssets(UpdateManifest manifest, Version releaseVersion)
    {
        ValidateManifest(manifest, releaseVersion, "GitCode");
        var full = ValidateAsset(manifest.Full, releaseVersion);
        var patches = ValidatePatches(manifest.Patches, releaseVersion);
        var delta = SelectMatchingPatch(patches);
        return new UpdateAssets(full, delta);
    }

    private UpdateAssets CreateGitHubAssets(
        UpdateManifest manifest,
        Version releaseVersion,
        GitHubRelease release)
    {
        ValidateManifest(manifest, releaseVersion, "GitHub");
        var full = MapGitHubAsset(ValidateAsset(manifest.Full, releaseVersion), release, releaseVersion);
        var patches = ValidatePatches(manifest.Patches, releaseVersion);
        var delta = SelectMatchingPatch(patches);
        UpdateAsset? githubDelta = null;
        if (delta is not null)
        {
            try
            {
                githubDelta = MapGitHubAsset(delta, release, releaseVersion);
            }
            catch (InvalidDataException)
            {
                // A missing mirror patch must not make its full package unavailable.
            }
        }

        return new UpdateAssets(full, githubDelta);
    }

    private static void ValidateManifest(UpdateManifest manifest, Version releaseVersion, string source)
    {
        if (manifest.SchemaVersion != 1 ||
            manifest.Full is null ||
            manifest.Patches is null ||
            !TryParseVersion(manifest.Version, out var manifestVersion) ||
            manifestVersion != releaseVersion)
            throw new InvalidDataException($"{source} 更新清单格式或版本号无效。");
    }

    private static ValidatedPatch[] ValidatePatches(List<UpdatePatch> patches, Version releaseVersion) =>
        patches.Select(patch =>
        {
            if (!TryParseVersion(patch.FromVersion, out var fromVersion))
                throw new InvalidDataException("更新清单中的增量基线版本无效。");

            return new ValidatedPatch(fromVersion, ValidateAsset(patch.Asset, releaseVersion));
        }).ToArray();

    private UpdateAsset? SelectMatchingPatch(IEnumerable<ValidatedPatch> patches)
    {
        var currentVersion = ParseVersion(CurrentVersion);
        var matching = patches.Where(patch => patch.FromVersion == currentVersion)
            .ToArray();
        if (matching.Length > 1)
            throw new InvalidDataException("更新清单包含重复的当前版本增量包。");
        return matching.SingleOrDefault()?.Asset;
    }

    private static UpdateAsset MapGitHubAsset(
        UpdateAsset asset,
        GitHubRelease release,
        Version releaseVersion)
    {
        var githubAsset = FindUniqueGitHubAsset(release, asset.Name, releaseVersion);
        return new UpdateAsset
        {
            Name = asset.Name,
            Url = githubAsset.Url,
            Sha256 = asset.Sha256,
            SizeBytes = asset.SizeBytes
        };
    }

    private static GitHubReleaseAsset FindUniqueGitHubAsset(
        GitHubRelease release,
        string name,
        Version releaseVersion)
    {
        var matches = (release.Assets ?? [])
            .Where(asset => asset.Name.Equals(name, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"GitHub 发行缺少唯一的 {name} 附件。");

        var asset = matches[0];
        var expectedPath = $"/mywen35-beep/XXB/releases/download/v{FormatVersion(releaseVersion)}/{Uri.EscapeDataString(name)}";
        if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.Equals(expectedPath, StringComparison.Ordinal) ||
            uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
            throw new InvalidDataException("GitHub 发行附件的下载地址无效。");

        return new GitHubReleaseAsset(asset.Name, uri.AbsoluteUri);
    }

    private async Task DownloadAssetAsync(
        UpdateAsset asset,
        string destination,
        UpdateDownloadSource source,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{destination}.{Guid.NewGuid():N}.download";
        using var response = await (downloadClient ?? Client).GetAsync(
            asset.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumDownloadBytes)
            throw new InvalidDataException("更新包超过允许大小。");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        var ownsTemporaryFile = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[131_072];
            long total = 0;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporaryFile = true;
                while (true)
                {
                    int read;
                    try
                    {
                        read = await ReadWithIdleTimeoutAsync(input, buffer, cancellationToken);
                    }
                    catch (IOException error)
                    {
                        throw new HttpRequestException("更新包下载连接中断。", error);
                    }
                    if (read == 0)
                        break;
                    total += read;
                    if (total > MaximumDownloadBytes)
                        throw new InvalidDataException("更新包超过允许大小。");

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hash.AppendData(buffer, 0, read);
                    progress?.Report(new UpdateDownloadProgress(source, asset.Name, total,
                        response.Content.Headers.ContentLength ?? asset.SizeBytes));
                }

                await output.FlushAsync(cancellationToken);
            }

            if (asset.SizeBytes > 0 && total != asset.SizeBytes)
                throw new InvalidDataException("更新包大小与清单不一致。");

            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(actualHash), Convert.FromHexString(asset.Sha256)))
                throw new InvalidDataException("更新包 SHA-256 校验失败。");

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, destination);
            ownsTemporaryFile = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LocalSaveException(destination, error);
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine(error);
                }
            }
        }
    }

    private string GetUniquePortablePackagePath(string assetName)
    {
        var fileName = Path.GetFileName(assetName);
        if (string.IsNullOrWhiteSpace(fileName) ||
            !fileName.Equals(assetName, StringComparison.Ordinal))
            throw new InvalidDataException("便携包文件名无效。");

        var extension = Path.GetExtension(fileName);
        var nameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
        for (var suffix = 0; suffix < 10_000; suffix++)
        {
            var suffixText = suffix == 0 ? "" : $" ({suffix})";
            var path = Path.Combine(packageRoot, $"{nameWithoutExtension}{suffixText}{extension}");
            if (!File.Exists(path) && !Directory.Exists(path))
                return path;
        }

        throw new LocalSaveException(Path.Combine(packageRoot, fileName),
            new IOException("当前文件夹中已有过多同名便携包。"));
    }

    private static string GetSourceName(UpdateDownloadSource source) =>
        source == UpdateDownloadSource.GitCode ? "GitCode 主线路" : "GitHub 备用线路";

    private static async Task<int> ReadWithIdleTimeoutAsync(
        Stream input,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(DownloadReadIdleTimeout);
        try
        {
            return await input.ReadAsync(buffer.AsMemory(), readTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("下载数据长时间无响应。");
        }
    }

    private static UpdateAsset ValidateAsset(UpdateAsset asset, Version releaseVersion)
    {
        var expectedUrl = new Uri(GetAssetDownloadUrl(releaseVersion, asset.Name));
        if (string.IsNullOrWhiteSpace(asset.Name) ||
            !Path.GetFileName(asset.Name).Equals(asset.Name, StringComparison.Ordinal) ||
            !Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Authority.Equals(expectedUrl.Authority, StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0 ||
            !uri.AbsolutePath.Equals(expectedUrl.AbsolutePath, StringComparison.Ordinal) ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0 ||
            asset.Sha256.Length != 64 ||
            asset.Sha256.Any(character => !Uri.IsHexDigit(character)) ||
            asset.SizeBytes is < 0 or > MaximumDownloadBytes)
            throw new InvalidDataException("更新清单中的下载资源无效。");

        return asset;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("XXB", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return client;
    }

    private static HttpClient CreateReleaseClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("XXB", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private static string GetAssetDownloadUrl(Version version, string name)
    {
        var tag = Uri.EscapeDataString($"v{FormatVersion(version)}");
        var fileName = Uri.EscapeDataString(name);
        return $"{GitCodeApiRoot}/releases/{tag}/attach_files/{fileName}/download";
    }

    private static string? GetReleaseNotes(string? body, string? tagName, Version expectedVersion)
    {
        if (!TryParseReleaseTag(tagName, out var releaseVersion) ||
            releaseVersion != expectedVersion ||
            string.IsNullOrWhiteSpace(body))
            return null;

        var notes = body.Trim();
        if (notes.Length > 12_000)
            notes = notes[..12_000];

        return string.Join(Environment.NewLine, notes
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(FormatReleaseNoteLine));
    }

    private static string FormatReleaseNoteLine(string line)
    {
        var content = line.TrimStart();
        var headingLength = content.TakeWhile(character => character == '#').Count();
        if (headingLength > 0 && headingLength < content.Length &&
            char.IsWhiteSpace(content[headingLength]))
            return content[(headingLength + 1)..];

        if (content.StartsWith("- ", StringComparison.Ordinal) ||
            content.StartsWith("* ", StringComparison.Ordinal))
            return $"• {content[2..]}";

        return line;
    }

    private static void AddArgument(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(value);
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0)
        {
            version = new Version(parsed.Major, parsed.Minor, parsed.Build);
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static bool TryParseReleaseTag(string? value, out Version version)
    {
        if (value is { Length: > 1 } &&
            (value[0] == 'v' || value[0] == 'V') &&
            TryParseVersion(value[1..], out version))
            return true;

        version = new Version(0, 0, 0);
        return false;
    }

    private static Version ParseVersion(string value) =>
        Version.TryParse(value, out var version) && version.Build >= 0
            ? new Version(version.Major, version.Minor, version.Build)
            : throw new InvalidDataException("版本号无效。");

    private static string FormatVersion(Version version) =>
        $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";

    private sealed record ReleaseCandidate(Version Version, UpdateAssets? Assets, string? ReleaseNotes);
    private sealed record ValidatedPatch(Version FromVersion, UpdateAsset Asset);

    private sealed class UpdateManifest
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("full")]
        public UpdateAsset Full { get; init; } = new();

        [JsonPropertyName("patches")]
        public List<UpdatePatch> Patches { get; init; } = [];
    }

    private sealed class GitCodeRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("release_status")]
        public string? ReleaseStatus { get; init; }

        [JsonPropertyName("assets")]
        public List<GitCodeReleaseAsset>? Assets { get; init; } = [];
    }

    private sealed class GitCodeReleaseAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = "";
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("draft")]
        public bool Draft { get; init; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; init; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAssetData>? Assets { get; init; } = [];
    }

    private sealed class GitHubReleaseAssetData
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = "";

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; init; } = "";
    }

    private sealed record GitHubReleaseAsset(string Name, string Url);

    private sealed class UpdatePatch
    {
        [JsonPropertyName("fromVersion")]
        public string? FromVersion { get; init; }

        [JsonPropertyName("asset")]
        public UpdateAsset Asset { get; init; } = new();
    }

    internal sealed class UpdateAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = "";

        [JsonPropertyName("url")]
        public string Url { get; init; } = "";

        [JsonPropertyName("sha256")]
        public string Sha256 { get; init; } = "";

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; init; }
    }

    internal sealed record UpdateAssets(UpdateAsset Full, UpdateAsset? Delta);

    internal sealed record UpdateCheckResult(
        string CurrentVersion,
        AvailableUpdate? Update,
        string? ReleaseNotes,
        string? SourceWarning);

    internal sealed record AvailableUpdate(
        string Version,
        UpdateAssets? GitCode,
        UpdateAssets? GitHub,
        string? ReleaseNotes);

    internal enum UpdateDownloadSource
    {
        GitCode,
        GitHub
    }

    internal sealed record DownloadedUpdate(
        string PackagePath,
        string Sha256,
        string Version);

    internal sealed class LocalSaveException(string path, Exception error)
        : Exception($"无法保存更新包到 {path}：{error.Message}", error)
    {
    }

    internal sealed record DownloadedPortablePackage(
        string PackagePath,
        UpdateDownloadSource Source);

    internal sealed record UpdateDownloadProgress(
        UpdateDownloadSource Source,
        string AssetName,
        long BytesDownloaded,
        long? TotalBytes);
}
