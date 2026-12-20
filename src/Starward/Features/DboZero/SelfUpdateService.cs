using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第九階段：更新器自更新「實際安裝」服務。
///
/// 流程：CheckAsync 查 GitHub Release（正式通道查 releases/latest；
/// 預覽通道查 releases 清單、含 prerelease）→ 挑可安裝 asset
/// （優先 win-x64 zip，其次 Setup/Installer exe）→ DownloadAsync 下載到
/// %LOCALAPPDATA%\DBOZeroLauncher\updates\&lt;tag&gt;\ 並校驗大小與 SHA-256
/// （GitHub asset digest 優先，其次同名 .sha256 / SHA256SUMS 附檔）→
/// PrepareInstall 產生安裝計畫 → LaunchInstallerAndExitHint 啟動 helper，
/// 呼叫端（UI）隨即關閉自身 → helper 等舊程序結束、備份、替換、重啟，
/// 失敗自動回復備份。
///
/// helper 設計（不用常駐外部程式）：
/// - zip 版：解壓到 updates\&lt;tag&gt;\staging\，由「新版 staging 裡的
///   DBOZero-Next.exe --apply-update &lt;manifest.json&gt;」執行替換。它跑在
///   安裝目錄之外，不會鎖住要被替換的檔案；App 必須在 OnLaunched
///   最前面呼叫 TryHandleApplyUpdateArgs，繞過單例（AppInstance）轉發
///   與托盤/RPC/協定邏輯（見 integration 整合片段）。
/// - Setup exe 版（Inno）：產生 updates\&lt;tag&gt;\update-helper.bat，
///   等舊 PID 結束後以 /VERYSILENT 執行安裝器，再重啟主程式。
///
/// 安全邊界：只接受 https 且主機在 GitHub 允許清單內的下載；zip 解壓
/// 防路徑穿越（zip-slip）；SHA-256 不符直接中止並刪檔；查不到 Release
/// （私人儲存庫 / 尚無 Release / 未授權）誠實回報，不假裝已是最新。
/// 本服務不顯示 UI：安裝前確認對話框由 MainView 整合片段負責。
/// </summary>
public static class SelfUpdateService
{

    #region 常數與路徑

    /// <summary>自更新來源儲存庫（與 stage5/7 的 CheckSelfUpdateAsync 相同）。</summary>
    public const string Repository = "ww123oo/DBOZero-Next"; // 公開 releases 專用倉庫（只放成品），源碼倉庫保持私人

    /// <summary>主程式 exe 名稱（publish 產物；zip 內必須找得到它）。</summary>
    public const string ExeName = "DBOZero-Next.exe";

    /// <summary>apply-update 模式參數（App.OnLaunched 最前面攔截）。</summary>
    public const string ApplyUpdateArg = "--apply-update";

    private const long MaxAssetBytes = 2L * 1024 * 1024 * 1024; // 2 GiB  sanity 上限
    private const int ParentExitTimeoutSeconds = 30;

    /// <summary>允許的下載主機（GitHub Release 下載與其轉址目標）。</summary>
    private static readonly string[] AllowedDownloadHosts =
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    };

    /// <summary>目前安裝目錄（exe 所在資料夾）。</summary>
    public static string InstallDir => AppContext.BaseDirectory.TrimEnd(
        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>更新暫存根目錄：%LOCALAPPDATA%\DBOZeroLauncher\updates。</summary>
    public static string UpdatesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DBOZeroLauncher", "updates");

    /// <summary>
    /// 目前版本字串：優先 AssemblyInformationalVersion（publish.bat 以
    /// -p:InformationalVersion 寫入，與 Release tag 對齊），去掉 +commit 後綴；
    /// 其次 AssemblyVersion。注意：若 csproj 的 Version 沒跟 tag 對齊，
    /// 版本比較會失準——發版流程見 README-安裝器與自更新說明.md。
    /// </summary>
    public static string CurrentVersion
    {
        get
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(info))
                {
                    int plus = info.IndexOf('+');
                    return (plus >= 0 ? info[..plus] : info).Trim();
                }
                return asm.GetName().Version?.ToString() ?? "0.0.0";
            }
            catch
            {
                return "0.0.0";
            }
        }
    }

    #endregion


    #region 公開型別

    public enum CheckStatus
    {
        /// <summary>已是最新（或目前版本比通道最新版還新，不自動降版）。</summary>
        UpToDate,
        /// <summary>有新版且有可安裝 asset。</summary>
        UpdateAvailable,
        /// <summary>有新版但沒有可安裝 asset（只有原始碼/不支援的檔案）。</summary>
        NoInstallableAsset,
        /// <summary>查不到 Release：私人儲存庫、尚無 Release 或未授權。</summary>
        NoReleaseOrPrivate,
        /// <summary>檢查失敗（網路、GitHub 錯誤、回應格式異常）。</summary>
        Failed,
    }

    public enum AssetKind
    {
        /// <summary>zip 資料夾版：解壓後由 staging 新版 exe 自行替換安裝目錄。</summary>
        Zip,
        /// <summary>Inno Setup 安裝器 exe：靜默安裝。</summary>
        SetupExe,
    }

    public enum HashStatus
    {
        /// <summary>SHA-256 校驗通過。</summary>
        Verified,
        /// <summary>Release 沒附雜湊（無 digest 也無 .sha256 附檔）：未校驗，PrepareInstall 一律拒絕安裝（stage12）。</summary>
        NoHashProvided,
        /// <summary>SHA-256 不符：已中止並刪檔，不可安裝。</summary>
        Mismatch,
    }

    public sealed class ReleaseAsset
    {
        public string Name { get; init; } = "";
        public long Size { get; init; }
        public string DownloadUrl { get; init; } = "";
        /// <summary>GitHub API 的 digest 欄位（如 "sha256:ab12…"），可能為 null。</summary>
        public string? Digest { get; init; }
        public AssetKind Kind { get; init; }
    }

    public sealed class ReleaseInfo
    {
        public string Tag { get; init; } = "";
        public string Name { get; init; } = "";
        public string HtmlUrl { get; init; } = "";
        public bool IsPrerelease { get; init; }
        public DateTimeOffset? PublishedAt { get; init; }
        public string Body { get; init; } = "";
        public IReadOnlyList<ReleaseAsset> Assets { get; init; } = Array.Empty<ReleaseAsset>();
        /// <summary>挑中的可安裝 asset；null 表示此 Release 無法自動安裝。</summary>
        public ReleaseAsset? SelectedAsset { get; init; }
    }

    public sealed class CheckResult
    {
        public CheckStatus Status { get; init; }
        /// <summary>可直接顯示的訊息（依 DboStrings 目前語言）。</summary>
        public string Message { get; init; } = "";
        public string CurrentVersion { get; init; } = "";
        public ReleaseInfo? Release { get; init; }
        public bool IsPreviewChannel { get; init; }
    }

    public sealed class DownloadProgress
    {
        public long BytesDone { get; init; }
        public long BytesTotal { get; init; }
        public string StageText { get; init; } = "";
    }

    public sealed class DownloadedUpdate
    {
        public ReleaseInfo Release { get; init; } = new();
        public ReleaseAsset Asset { get; init; } = new();
        /// <summary>下載完成的檔案路徑（updates\&lt;tag&gt;\&lt;asset&gt;）。</summary>
        public string FilePath { get; init; } = "";
        public HashStatus Hash { get; init; }
        /// <summary>實際算出的 SHA-256（小寫 hex）。</summary>
        public string Sha256 { get; init; } = "";
    }

    /// <summary>安裝計畫：LaunchInstaller 啟動 helper 後，UI 應立即關閉自身。</summary>
    public sealed class InstallPlan
    {
        public AssetKind Kind { get; init; }
        /// <summary>要啟動的 helper（staging 的 DBOZero-Next.exe 或 update-helper.bat）。</summary>
        public string HelperPath { get; init; } = "";
        public string HelperArguments { get; init; } = "";
        /// <summary>helper 日誌路徑（失敗時給使用者看）。</summary>
        public string LogPath { get; init; } = "";
        /// <summary>安裝目錄不可寫（例如裝在 Program Files）時為 false，UI 應改引導手動跑 Setup。</summary>
        public bool InstallDirWritable { get; init; } = true;
        public string Message { get; init; } = "";
    }

    #endregion


    #region 檢查更新

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            // 下載大檔不能用固定 Timeout；檢查與下載各自用 CancellationToken 控時。
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // GitHub API 要求帶 User-Agent，否則回 403
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DBOZero-Next");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }


    /// <summary>
    /// 查最新 Release 並與目前版本比較。
    /// previewChannel=false：只查正式版（releases/latest，GitHub 自動排除 prerelease）。
    /// previewChannel=true：查 releases 清單（含 prerelease，排除 draft），
    /// 取版本最高者（同版本取發布時間較新者）——預覽版比正式版舊時仍以正式版為準。
    /// 私人儲存庫 / 無 Release / 未授權一律誠實回 NoReleaseOrPrivate。
    /// </summary>
    public static async Task<CheckResult> CheckAsync(
        bool previewChannel, CancellationToken cancellationToken = default)
    {
        string current = CurrentVersion;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            string url = previewChannel
                ? $"https://api.github.com/repos/{Repository}/releases?per_page=20"
                : $"https://api.github.com/repos/{Repository}/releases/latest";

            using HttpResponseMessage response = await Http
                .GetAsync(url, timeout.Token).ConfigureAwait(false);

            if ((response.StatusCode is HttpStatusCode.NotFound
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                && !IsRateLimited(response))
            {
                return new CheckResult
                {
                    Status = CheckStatus.NoReleaseOrPrivate,
                    CurrentVersion = current,
                    IsPreviewChannel = previewChannel,
                    Message = DboStrings.Get(DboStrings.Keys.SelfUpdateNoReleaseAny),
                };
            }
            if (IsRateLimited(response))
            {
                return Fail(current, previewChannel,
                    DboStrings.Get(DboStrings.Keys.SelfUpdateRateLimited));
            }
            if (!response.IsSuccessStatusCode)
            {
                return Fail(current, previewChannel,
                    DboStrings.Format(DboStrings.Keys.SelfUpdateCheckHttpFailed, (int)response.StatusCode, response.ReasonPhrase));
            }

            string json = await response.Content
                .ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);

            ReleaseInfo? release = previewChannel
                ? PickBestRelease(doc.RootElement)
                : ParseRelease(doc.RootElement);

            if (release is null || string.IsNullOrWhiteSpace(release.Tag))
            {
                return new CheckResult
                {
                    Status = CheckStatus.NoReleaseOrPrivate,
                    CurrentVersion = current,
                    IsPreviewChannel = previewChannel,
                    Message = previewChannel
                        ? DboStrings.Get(DboStrings.Keys.SelfUpdateNoReleasePreviewList)
                        : DboStrings.Get(DboStrings.Keys.SelfUpdateNoReleaseStable),
                };
            }

            int cmp = CompareVersions(release.Tag, current);
            string channelText = DboStrings.Get(release.IsPrerelease ? DboStrings.Keys.ChannelPreviewWord : DboStrings.Keys.ChannelStableWord);
            if (cmp <= 0)
            {
                return new CheckResult
                {
                    Status = CheckStatus.UpToDate,
                    CurrentVersion = current,
                    IsPreviewChannel = previewChannel,
                    Release = release,
                    Message = cmp == 0
                        ? DboStrings.Format(DboStrings.Keys.SelfUpdateUpToDateFormat, current)
                        : DboStrings.Format(DboStrings.Keys.SelfUpdateNewerThanChannelFormat, current, channelText, release.Tag, release.HtmlUrl),
                };
            }
            if (release.SelectedAsset is null)
            {
                return new CheckResult
                {
                    Status = CheckStatus.NoInstallableAsset,
                    CurrentVersion = current,
                    IsPreviewChannel = previewChannel,
                    Release = release,
                    Message = DboStrings.Format(DboStrings.Keys.SelfUpdateNoAssetFormat, channelText, release.Tag, release.HtmlUrl),
                };
            }
            return new CheckResult
            {
                Status = CheckStatus.UpdateAvailable,
                CurrentVersion = current,
                IsPreviewChannel = previewChannel,
                Release = release,
                Message = DboStrings.Format(DboStrings.Keys.SelfUpdateAvailableFormat, channelText, release.Tag, current, release.SelectedAsset.Name, FormatBytes(release.SelectedAsset.Size)),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(current, previewChannel, DboStrings.Get(DboStrings.Keys.SelfUpdateCheckTimeout));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(current, previewChannel, DboStrings.Format(DboStrings.Keys.SelfUpdateCheckFailed, ex.Message));
        }
    }


    private static CheckResult Fail(string current, bool preview, string message) => new()
    {
        Status = CheckStatus.Failed,
        CurrentVersion = current,
        IsPreviewChannel = preview,
        Message = message,
    };


    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }
        // GitHub 主要速率上限以 403 + X-RateLimit-Remaining: 0 表示
        return response.StatusCode == HttpStatusCode.Forbidden
            && response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? values)
            && values.Any(v => v.Trim() == "0");
    }


    private static ReleaseInfo? PickBestRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            return ParseRelease(root);
        }
        ReleaseInfo? best = null;
        foreach (JsonElement item in root.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out JsonElement draft)
                && draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }
            ReleaseInfo? candidate = ParseRelease(item);
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.Tag))
            {
                continue;
            }
            if (best is null)
            {
                best = candidate;
                continue;
            }
            int cmp = CompareVersions(candidate.Tag, best.Tag);
            if (cmp > 0 || cmp == 0
                && (candidate.PublishedAt ?? DateTimeOffset.MinValue)
                   > (best.PublishedAt ?? DateTimeOffset.MinValue))
            {
                best = candidate;
            }
        }
        return best;
    }


    private static ReleaseInfo? ParseRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        string tag = GetString(root, "tag_name");
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out JsonElement assetArray)
            && assetArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in assetArray.EnumerateArray())
            {
                string name = GetString(a, "name");
                string url = GetString(a, "browser_download_url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }
                long size = a.TryGetProperty("size", out JsonElement sizeEl)
                    && sizeEl.TryGetInt64(out long parsed) ? parsed : 0;
                string? digest = GetString(a, "digest");
                assets.Add(new ReleaseAsset
                {
                    Name = name,
                    Size = size,
                    DownloadUrl = url,
                    Digest = string.IsNullOrWhiteSpace(digest) ? null : digest,
                    Kind = ClassifyAsset(name),
                });
            }
        }
        DateTimeOffset? published = null;
        string publishedText = GetString(root, "published_at");
        if (DateTimeOffset.TryParse(publishedText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
        {
            published = dto;
        }
        return new ReleaseInfo
        {
            Tag = tag,
            Name = GetString(root, "name"),
            HtmlUrl = GetString(root, "html_url"),
            IsPrerelease = root.TryGetProperty("prerelease", out JsonElement pre)
                && pre.ValueKind == JsonValueKind.True,
            PublishedAt = published,
            Body = GetString(root, "body"),
            Assets = assets,
            SelectedAsset = SelectAsset(assets),
        };
    }


    private static string GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out JsonElement el)
           && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";


    private static AssetKind ClassifyAsset(string name)
        => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? AssetKind.Zip
            : AssetKind.SetupExe;


    /// <summary>
    /// 挑可安裝 asset。命名約定（publish.bat / Inno 產出，發版請照此命名）：
    /// DBOZero-Next-&lt;版本&gt;-win-x64.zip、DBOZero-Next-Setup-&lt;版本&gt;.exe，
    /// 可附 &lt;檔名&gt;.sha256 或 SHA256SUMS.txt。
    /// 優先序：win-x64 zip &gt; 其他 zip &gt; Setup/Installer exe。
    /// 排除：.sha256/.sig/.txt 等附檔、arm64/x86/32 位元、symbols/source。
    /// 單一非 Setup 的 exe 不視為可安裝（資料夾版缺 dll 無法只換 exe）。
    /// </summary>
    private static ReleaseAsset? SelectAsset(IReadOnlyList<ReleaseAsset> assets)
    {
        ReleaseAsset? best = null;
        int bestScore = -1;
        foreach (ReleaseAsset asset in assets)
        {
            string lower = asset.Name.ToLowerInvariant();
            if (lower.EndsWith(".sha256") || lower.EndsWith(".sig")
                || lower.EndsWith(".txt") || lower.EndsWith(".json")
                || lower.Contains("arm64") || lower.Contains("x86")
                || lower.Contains("win32") || lower.Contains("symbols")
                || lower.Contains("source"))
            {
                continue;
            }
            int score;
            if (lower.EndsWith(".zip"))
            {
                score = lower.Contains("win-x64") || lower.Contains("x64") ? 100 : 80;
            }
            else if (lower.EndsWith(".exe")
                     && (lower.Contains("setup") || lower.Contains("installer")))
            {
                score = 60;
            }
            else
            {
                continue;
            }
            if (score > bestScore || score == bestScore && best is not null
                && asset.Size > best.Size)
            {
                best = asset;
                bestScore = score;
            }
        }
        return best;
    }

    #endregion


    #region 下載與校驗

    /// <summary>
    /// 下載 asset 到 updates\&lt;tag&gt;\（先寫 .part，完成才改名），
    /// 校驗大小與 SHA-256。雜湊來源優先序：asset digest（GitHub API）→
    /// 同名 &lt;asset&gt;.sha256 附檔 → SHA256SUMS(.txt) 附檔內對應行。
    /// 不符時刪檔並擲 InvalidOperationException；無雜湊時回 HashStatus.NoHashProvided，
    /// PrepareInstall 會拒絕安裝（stage12：無 hash 不裝，不再交 UI 二次確認放行）。
    /// 取消時清掉 .part。
    /// </summary>
    public static async Task<DownloadedUpdate> DownloadAsync(
        ReleaseInfo release,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ReleaseAsset asset = release.SelectedAsset
            ?? throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateNoInstallableFile));
        if (asset.Size > MaxAssetBytes)
        {
            throw new InvalidOperationException(
                DboStrings.Format(DboStrings.Keys.SelfUpdateAssetTooLargeFormat, FormatBytes(asset.Size)));
        }
        ValidateDownloadUrl(asset.DownloadUrl);

        string dir = Path.Combine(UpdatesRoot, SanitizeFolderName(release.Tag));
        Directory.CreateDirectory(dir);
        string finalPath = Path.Combine(dir, Path.GetFileName(asset.Name));
        string partPath = finalPath + ".part";

        try
        {
            progress?.Report(new DownloadProgress
            {
                BytesTotal = asset.Size,
                StageText = DboStrings.Format(DboStrings.Keys.SelfUpdateDownloadingFormat, asset.Name),
            });

            using HttpResponseMessage response = await Http.GetAsync(
                asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            // 轉址後的主機也要在允許清單內（防 asset 連結被換成外部主機）
            if (response.RequestMessage?.RequestUri is Uri finalUri)
            {
                ValidateDownloadUrl(finalUri.ToString());
            }
            long total = response.Content.Headers.ContentLength ?? asset.Size;

            await using (Stream source = await response.Content
                .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(partPath, FileMode.Create,
                FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                    done += read;
                    if (done > MaxAssetBytes)
                    {
                        throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateDownloadTooLarge));
                    }
                    progress?.Report(new DownloadProgress
                    {
                        BytesDone = done,
                        BytesTotal = total,
                        StageText = DboStrings.Format(DboStrings.Keys.SelfUpdateDownloadingProgressFormat, asset.Name, FormatBytes(done), FormatBytes(total)),
                    });
                }
            }

            var info = new FileInfo(partPath);
            if (asset.Size > 0 && info.Length != asset.Size)
            {
                throw new InvalidOperationException(
                    DboStrings.Format(DboStrings.Keys.SelfUpdateSizeMismatchFormat, FormatBytes(asset.Size), FormatBytes(info.Length)));
            }

            progress?.Report(new DownloadProgress
            {
                BytesDone = info.Length,
                BytesTotal = total,
                StageText = DboStrings.Get(DboStrings.Keys.SelfUpdateVerifyingHash),
            });
            string sha256 = await ComputeSha256Async(partPath, cancellationToken)
                .ConfigureAwait(false);
            string? expected = await ResolveExpectedHashAsync(release, asset, cancellationToken)
                .ConfigureAwait(false);

            HashStatus hashStatus;
            if (string.IsNullOrWhiteSpace(expected))
            {
                hashStatus = HashStatus.NoHashProvided;
            }
            else if (string.Equals(expected.Trim(), sha256, StringComparison.OrdinalIgnoreCase))
            {
                hashStatus = HashStatus.Verified;
            }
            else
            {
                throw new InvalidOperationException(
                    DboStrings.Get(DboStrings.Keys.SelfUpdateHashMismatch));
            }

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }
            File.Move(partPath, finalPath);

            return new DownloadedUpdate
            {
                Release = release,
                Asset = asset,
                FilePath = finalPath,
                Hash = hashStatus,
                Sha256 = sha256,
            };
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }


    private static async Task<string> ComputeSha256Async(
        string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken)
            .ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }


    private static async Task<string?> ResolveExpectedHashAsync(
        ReleaseInfo release, ReleaseAsset asset, CancellationToken cancellationToken)
    {
        // 1) GitHub API digest："sha256:<hex>"
        if (!string.IsNullOrWhiteSpace(asset.Digest))
        {
            string digest = asset.Digest.Trim();
            int colon = digest.IndexOf(':');
            string hex = colon >= 0 ? digest[(colon + 1)..] : digest;
            if (IsSha256Hex(hex))
            {
                return hex;
            }
        }
        // 2) 附檔：<asset>.sha256 或 SHA256SUMS(.txt)
        foreach (ReleaseAsset sidecar in release.Assets)
        {
            string lower = sidecar.Name.ToLowerInvariant();
            bool isPerFile = string.Equals(sidecar.Name, asset.Name + ".sha256",
                StringComparison.OrdinalIgnoreCase);
            bool isSums = lower is "sha256sums" or "sha256sums.txt" or "checksums.txt";
            if (!isPerFile && !isSums)
            {
                continue;
            }
            try
            {
                ValidateDownloadUrl(sidecar.DownloadUrl);
                using var timeout = CancellationTokenSource
                    .CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                string text = await Http.GetStringAsync(sidecar.DownloadUrl, timeout.Token)
                    .ConfigureAwait(false);
                if (text.Length > 1024 * 1024)
                {
                    continue;
                }
                foreach (string rawLine in text.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length < 64)
                    {
                        continue;
                    }
                    string hex = line[..64];
                    if (!IsSha256Hex(hex))
                    {
                        continue;
                    }
                    // SHA256SUMS 格式："<hex>  <檔名>" 或 "<hex> *<檔名>"；
                    // 單檔 .sha256 可能只有 hex 一行。
                    if (isPerFile || line.Contains(asset.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return hex;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 附檔抓不到就當無雜湊，交 UI 明示未校驗，不假裝通過
            }
        }
        return null;
    }


    private static bool IsSha256Hex(string text)
        => text.Length == 64 && text.All(c =>
            c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');


    private static void ValidateDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !AllowedDownloadHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(DboStrings.Format(DboStrings.Keys.SelfUpdateUrlNotAllowedFormat, url));
        }
    }

    #endregion


    #region 安裝計畫（helper 啟動）

    /// <summary>
    /// 準備安裝：zip 先解壓到 staging 並驗證含 DBOZero-Next.exe、寫 manifest；
    /// Setup exe 產生等待舊程序結束的 update-helper.bat。
    /// 本方法不關閉自身；UI 取得計畫並經使用者確認後呼叫 LaunchInstaller，
    /// 然後立即關閉自身（helper 會等本程序結束才替換檔案）。
    /// </summary>
    public static InstallPlan PrepareInstall(DownloadedUpdate update, bool relaunchHidden = false)
    {
        // stage12（審查 7）：無 SHA-256 校驗一律拒裝，不再交 UI 二次確認放行。
        // Mismatch 理論上在 DownloadAsync 已中止刪檔，這裡再擋一次防手構物件繞過。
        if (update.Hash != HashStatus.Verified)
        {
            throw new InvalidOperationException(
                "Self-update refused: the release asset has no verified SHA-256 hash "
                + $"(hash status: {update.Hash}). Publish a digest or .sha256 sidecar with the release.");
        }
        string tagDir = Path.GetDirectoryName(update.FilePath)
            ?? throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateBadDownloadPath));
        // 下載檔必須落在 updates 目錄內；否則下面的 staging 清理可能刪到任意目錄。
        if (!IsStrictlyUnder(tagDir, UpdatesRoot))
        {
            throw new InvalidOperationException(
                "Self-update refused: downloaded file is outside the updates directory: "
                + update.FilePath);
        }
        string logPath = Path.Combine(tagDir, "apply-update.log");
        bool writable = IsDirectoryWritable(InstallDir);

        if (update.Asset.Kind == AssetKind.SetupExe)
        {
            string batPath = Path.Combine(tagDir, "update-helper.bat");
            File.WriteAllText(batPath,
                BuildSetupHelperBat(update.FilePath, InstallDir, Environment.ProcessId, logPath),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new InstallPlan
            {
                Kind = AssetKind.SetupExe,
                HelperPath = batPath,
                HelperArguments = "",
                LogPath = logPath,
                InstallDirWritable = writable,
                Message = writable
                    ? DboStrings.Get(DboStrings.Keys.SelfUpdatePlanSetup)
                    : DboStrings.Get(DboStrings.Keys.SelfUpdatePlanSetupNotWritable),
            };
        }

        // zip：解壓到 staging（同 tag 目錄下），驗證後由 staging 新版 exe 執行替換
        string stagingDir = Path.Combine(tagDir, "staging");
        if (Directory.Exists(stagingDir))
        {
            Directory.Delete(stagingDir, recursive: true);
        }
        Directory.CreateDirectory(stagingDir);
        ExtractZipSafely(update.FilePath, stagingDir);
        string contentRoot = FindContentRoot(stagingDir)
            ?? throw new InvalidOperationException(
                DboStrings.Format(DboStrings.Keys.SelfUpdateZipMissingExeFormat, ExeName));

        var manifest = new ApplyManifest
        {
            Tag = update.Release.Tag,
            StagingDir = contentRoot,
            TargetDir = InstallDir,
            ExeName = ExeName,
            ParentPid = Environment.ProcessId,
            RelaunchHidden = relaunchHidden,
            LogPath = logPath,
            BackupDir = Path.Combine(tagDir, "backup"),
        };
        string manifestPath = Path.Combine(tagDir, "apply-manifest.json");
        File.WriteAllText(manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return new InstallPlan
        {
            Kind = AssetKind.Zip,
            HelperPath = Path.Combine(contentRoot, ExeName),
            HelperArguments = $"{ApplyUpdateArg} \"{manifestPath}\"",
            LogPath = logPath,
            InstallDirWritable = writable,
            Message = writable
                ? DboStrings.Get(DboStrings.Keys.SelfUpdatePlanZip)
                : DboStrings.Get(DboStrings.Keys.SelfUpdatePlanZipNotWritable),
        };
    }


    /// <summary>啟動 helper。成功後呼叫端必須立即關閉自身，helper 才會開始替換。</summary>
    public static void LaunchInstaller(InstallPlan plan)
    {
        if (plan.Kind == AssetKind.Zip && !plan.InstallDirWritable)
        {
            throw new InvalidOperationException(plan.Message);
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = plan.HelperPath,
            Arguments = plan.HelperArguments,
            UseShellExecute = plan.Kind == AssetKind.SetupExe, // bat 需 shell 啟動
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(plan.HelperPath) ?? InstallDir,
        };
        if (Process.Start(startInfo) is null)
        {
            throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateLaunchHelperFailed));
        }
    }


    /// <summary>
    /// Setup 版 helper bat（純 ASCII；路徑可能含中文，以引號包覆並切換 UTF-8 code page）。
    /// 等舊 PID 結束 → Inno 靜默安裝 → 重啟主程式；安裝失敗也重啟舊版並寫 log。
    /// </summary>
    private static string BuildSetupHelperBat(
        string setupPath, string installDir, int parentPid, string logPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("setlocal EnableDelayedExpansion");
        sb.AppendLine($"set \"SETUP={setupPath}\"");
        sb.AppendLine($"set \"APPDIR={installDir}\"");
        sb.AppendLine($"set \"LOG={logPath}\"");
        sb.AppendLine($"set \"PID={parentPid}\"");
        sb.AppendLine("echo [%DATE% %TIME%] waiting for old process %PID% >> \"%LOG%\"");
        sb.AppendLine("set /a TRIES=0");
        sb.AppendLine(":waitloop");
        sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
        sb.AppendLine("if errorlevel 1 goto install");
        sb.AppendLine("set /a TRIES+=1");
        sb.AppendLine("if !TRIES! GEQ 60 goto install");
        sb.AppendLine("timeout /t 1 /nobreak >nul");
        sb.AppendLine("goto waitloop");
        sb.AppendLine(":install");
        sb.AppendLine("echo [%DATE% %TIME%] running setup silently >> \"%LOG%\"");
        sb.AppendLine("\"%SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /LOG=\"%LOG%.setup.log\"");
        sb.AppendLine("set SETUPRC=!ERRORLEVEL!");
        sb.AppendLine("echo [%DATE% %TIME%] setup exit code !SETUPRC! >> \"%LOG%\"");
        // 安裝成功時 Inno 腳本的 ssPostInstall 已負責重啟；失敗才由這裡重啟舊版，避免雙開
        sb.AppendLine($"if !SETUPRC! NEQ 0 if exist \"%APPDIR%\\{ExeName}\" start \"\" \"%APPDIR%\\{ExeName}\"");
        sb.AppendLine("endlocal");
        return sb.ToString();
    }


    /// <summary>zip 解壓並防路徑穿越：每個項目都必須落在 staging 內。</summary>
    private static void ExtractZipSafely(string zipPath, string stagingDir)
    {
        string root = Path.GetFullPath(stagingDir);
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue; // 資料夾項目
            }
            string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    DboStrings.Format(DboStrings.Keys.SelfUpdateUnsafeZipPathFormat, entry.FullName));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }


    /// <summary>zip 內容根目錄：根層有 exe 用根層；只有單一頂層資料夾且內含 exe 則用該資料夾。</summary>
    private static string? FindContentRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, ExeName)))
        {
            return stagingDir;
        }
        string[] subDirs = Directory.GetDirectories(stagingDir);
        string[] files = Directory.GetFiles(stagingDir);
        if (subDirs.Length == 1 && files.Length == 0
            && File.Exists(Path.Combine(subDirs[0], ExeName)))
        {
            return subDirs[0];
        }
        return null;
    }


    public static bool IsDirectoryWritable(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".dbozero-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    #endregion


    #region --apply-update 模式（由 staging 新版 exe 執行）

    /// <summary>apply-update manifest（JSON）。public 是為了 System.Text.Json 反序列化。</summary>
    public sealed class ApplyManifest
    {
        public string Tag { get; set; } = "";
        public string StagingDir { get; set; } = "";
        public string TargetDir { get; set; } = "";
        public string ExeName { get; set; } = "DBOZero-Next.exe";
        public int ParentPid { get; set; }
        public bool RelaunchHidden { get; set; }
        public string LogPath { get; set; } = "";
        public string BackupDir { get; set; } = "";
    }


    /// <summary>
    /// App.OnLaunched 最前面呼叫：args 含 --apply-update &lt;manifest&gt; 時
    /// 同步執行替換（等舊程序結束 → 備份 → 替換 → 重啟；失敗回復備份並重啟舊版），
    /// 回傳 true 表示已處理、App 應直接 Environment.Exit(0)，不要建視窗/托盤/RPC。
    /// 必須在 AppInstance 單例註冊之前呼叫，否則會被轉發給舊實例而失效。
    /// 本方法不擲例外。
    /// </summary>
    public static bool TryHandleApplyUpdateArgs(string[] args)
    {
        int index = Array.IndexOf(args, ApplyUpdateArg);
        if (index < 0)
        {
            return false;
        }
        string manifestPath = index + 1 < args.Length ? args[index + 1] : "";
        try
        {
            ApplyUpdate(manifestPath);
        }
        catch
        {
            // ApplyUpdate 內部已寫 log 並嘗試回復/重啟；這裡只保證不崩潰
        }
        return true;
    }


    private static void ApplyUpdate(string manifestPath)
    {
        ApplyManifest manifest = JsonSerializer.Deserialize<ApplyManifest>(
            File.ReadAllText(manifestPath))
            ?? throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateManifestEmpty));

        // stage12（審查 4）：manifest 視為不可信輸入。任何刪除/覆寫之前，
        // 先把三個目錄限制在合法範圍並查 pairwise 重疊；不合法直接中止，
        // 不刪任何東西。合法形狀（PrepareInstall 產生的）：
        //   StagingDir / BackupDir：updates 目錄的真子目錄；
        //   TargetDir：既有安裝目錄（不在 updates 內、非磁碟根目錄、
        //              內含 DBOZero-Next.exe）；ExeName 固定為 DBOZero-Next.exe，
        //              不接受 manifest 指定任意 exe 來重啟。
        // 注意 helper 跑在 staging 裡，InstallDir 指的是 staging，
        // 不能拿來比對 TargetDir，故 target 以「含 exe 的既有目錄 +
        // 不與 staging/backup/updates 重疊」界定。
        if (string.IsNullOrWhiteSpace(manifest.StagingDir)
            || string.IsNullOrWhiteSpace(manifest.TargetDir)
            || string.IsNullOrWhiteSpace(manifest.BackupDir))
        {
            throw new InvalidOperationException(
                "apply-update refused: manifest StagingDir/TargetDir/BackupDir must not be empty.");
        }
        string staging = Path.GetFullPath(manifest.StagingDir);
        string target = Path.GetFullPath(manifest.TargetDir);
        string backup = Path.GetFullPath(manifest.BackupDir);
        string exeName = ExeName;
        if (!string.Equals(Path.GetFileName(manifest.ExeName), ExeName,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "apply-update refused: manifest ExeName must be " + ExeName + ".");
        }
        string targetExe = Path.Combine(target, exeName);

        // log 只准寫在 updates 目錄內，否則退回預設 log 路徑（不讓 manifest
        // 指定任意檔案附加寫入）。
        string logPath = !string.IsNullOrWhiteSpace(manifest.LogPath)
                && IsStrictlyUnder(Path.GetFullPath(manifest.LogPath), UpdatesRoot)
            ? Path.GetFullPath(manifest.LogPath)
            : Path.Combine(UpdatesRoot, "apply-update.log");
        void Log(string text) => AppendLog(logPath, text);

        Log($"apply-update start: tag={manifest.Tag} staging={staging} target={target}");
        bool validated = false;
        try
        {
            if (!IsStrictlyUnder(staging, UpdatesRoot)
                || !IsStrictlyUnder(backup, UpdatesRoot))
            {
                throw new InvalidOperationException(
                    "apply-update refused: staging and backup must be inside the updates directory.");
            }
            if (IsSameOrNested(target, UpdatesRoot)
                || IsSameOrNested(UpdatesRoot, target)
                || string.Equals(target.TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    (Path.GetPathRoot(target) ?? "").TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "apply-update refused: target must be an install directory outside "
                    + "the updates directory and must not be a drive root.");
            }
            // 三者 pairwise 不可相同或互相包含（backup 在 target 內會被
            // 清 target 時一起刪掉；staging 在 backup 內同理）。
            if (PathsOverlap(staging, target)
                || PathsOverlap(staging, backup)
                || PathsOverlap(target, backup))
            {
                throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateStagingOverlap));
            }
            // 基本驗證：staging 含新版 exe、target 是既有安裝目錄
            if (!File.Exists(Path.Combine(staging, exeName)))
            {
                throw new InvalidOperationException(DboStrings.Format(DboStrings.Keys.SelfUpdateStagingExeMissingFormat, exeName));
            }
            if (!File.Exists(targetExe))
            {
                throw new InvalidOperationException(DboStrings.Format(DboStrings.Keys.SelfUpdateTargetExeMissingFormat, exeName));
            }
            validated = true;

            WaitForParentExit(manifest.ParentPid, Log);

            // 1) 完整備份舊版（排除便攜 data\，它不屬於程式檔案、原地保留）
            if (Directory.Exists(backup))
            {
                Directory.Delete(backup, recursive: true);
            }
            CopyDirectory(target, backup, excludeTopLevelName: "data");
            Log($"backup done: {backup}");

            try
            {
                // 2) 清掉舊程式檔案（保留 data\），再複製新版
                DeleteDirectoryContents(target, excludeTopLevelName: "data");
                CopyDirectory(staging, target, excludeTopLevelName: null);

                // 3) 驗證新版 exe 存在且非空
                var newExe = new FileInfo(targetExe);
                if (!newExe.Exists || newExe.Length == 0)
                {
                    throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.SelfUpdateReplacedExeMissing));
                }
                Log("replace done");
            }
            catch (Exception replaceEx)
            {
                Log($"replace failed, restoring backup: {replaceEx.Message}");
                DeleteDirectoryContents(target, excludeTopLevelName: "data");
                CopyDirectory(backup, target, excludeTopLevelName: null);
                Log("backup restored");
                throw;
            }

            Relaunch(targetExe, manifest.RelaunchHidden, Log);
            Log("apply-update success");
        }
        catch (Exception ex)
        {
            Log($"apply-update failed: {ex}");
            // 盡力重啟（新版或已回復的舊版），不要讓使用者面對消失的程式；
            // 但 manifest 路徑驗證未通過時不重啟它指定的任意 exe。
            try
            {
                if (validated && File.Exists(targetExe))
                {
                    Relaunch(targetExe, manifest.RelaunchHidden, Log);
                }
            }
            catch (Exception relaunchEx)
            {
                Log($"relaunch failed: {relaunchEx.Message}");
            }
        }
    }


    private static void WaitForParentExit(int parentPid, Action<string> log)
    {
        if (parentPid <= 0 || parentPid == Environment.ProcessId)
        {
            return;
        }
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            if (parent.WaitForExit(ParentExitTimeoutSeconds * 1000))
            {
                log($"old process {parentPid} exited");
                return;
            }
            // 等不到就中止：絕不強殺舊程序、也不在檔案被鎖時硬替換
            throw new InvalidOperationException(
                DboStrings.Format(DboStrings.Keys.SelfUpdateParentNotExitedFormat, parentPid, ParentExitTimeoutSeconds));
        }
        catch (ArgumentException)
        {
            log($"old process {parentPid} already gone");
        }
    }


    private static void Relaunch(string exePath, bool hidden, Action<string> log)
    {
        // 只允許 --hide 一種重啟參數，不轉發任意參數
        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = hidden ? "--hide" : "",
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
        });
        log($"relaunched {exePath}{(hidden ? " --hide" : "")}");
    }


    private static bool IsSameOrNested(string a, string b)
    {
        string fullA = Path.GetFullPath(a).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullB = Path.GetFullPath(b).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase)
            || fullA.StartsWith(fullB + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>a 是 b 的真子路徑（在 b 之內且不等於 b）。</summary>
    private static bool IsStrictlyUnder(string a, string b)
        => IsSameOrNested(a, b)
           && !string.Equals(
               Path.GetFullPath(a).TrimEnd(
                   Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
               Path.GetFullPath(b).TrimEnd(
                   Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
               StringComparison.OrdinalIgnoreCase);


    /// <summary>兩目錄相同或任一包含另一（任一方向重疊都算）。</summary>
    private static bool PathsOverlap(string a, string b)
        => IsSameOrNested(a, b) || IsSameOrNested(b, a);


    private static void CopyDirectory(string source, string destination,
        string? excludeTopLevelName)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)),
                overwrite: true);
        }
        foreach (string dir in Directory.GetDirectories(source))
        {
            string name = Path.GetFileName(dir);
            if (excludeTopLevelName is not null
                && string.Equals(name, excludeTopLevelName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            CopyDirectory(dir, Path.Combine(destination, name), excludeTopLevelName: null);
        }
    }


    private static void DeleteDirectoryContents(string dir, string? excludeTopLevelName)
    {
        foreach (string file in Directory.GetFiles(dir))
        {
            File.Delete(file);
        }
        foreach (string sub in Directory.GetDirectories(dir))
        {
            string name = Path.GetFileName(sub);
            if (excludeTopLevelName is not null
                && string.Equals(name, excludeTopLevelName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Directory.Delete(sub, recursive: true);
        }
    }


    private static void AppendLog(string logPath, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // log 寫不進去不影響更新本身
        }
    }

    #endregion


    #region 版本比較與雜項

    /// <summary>
    /// 語意化版本比較（容忍 v 前綴與 1.6 / 1.6.48.0 等寫法）：
    /// 回傳 &gt;0 表示 a 較新、0 相同、&lt;0 a 較舊。
    /// 正式版 &gt; 同核心的預覽版（1.7.0 &gt; 1.7.0-preview.2 &gt; 1.6.48）。
    /// 無法解析時（stage12，審查 17）採對稱規則，絕不兩邊都回「a 較新」：
    /// 可解析者視為較新（垃圾版本字串永遠贏不過真版本，降版保護不被繞過）；
    /// 兩邊都不可解析時退回序數字串比較（對稱，相同回 0）。
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        bool okA = TryParseVersion(a, out long[] coreA, out string[] preA);
        bool okB = TryParseVersion(b, out long[] coreB, out string[] preB);
        if (!okA || !okB)
        {
            if (okA != okB)
            {
                return okA ? 1 : -1;
            }
            int cmp = string.Compare(NormalizeTag(a), NormalizeTag(b),
                StringComparison.OrdinalIgnoreCase);
            return cmp > 0 ? 1 : cmp < 0 ? -1 : 0;
        }
        int length = Math.Max(coreA.Length, coreB.Length);
        for (int i = 0; i < length; i++)
        {
            long va = i < coreA.Length ? coreA[i] : 0;
            long vb = i < coreB.Length ? coreB[i] : 0;
            if (va != vb)
            {
                return va > vb ? 1 : -1;
            }
        }
        // 核心相同：無預覽後綴者較新
        if (preA.Length == 0 && preB.Length == 0)
        {
            return 0;
        }
        if (preA.Length == 0)
        {
            return 1;
        }
        if (preB.Length == 0)
        {
            return -1;
        }
        for (int i = 0; i < Math.Max(preA.Length, preB.Length); i++)
        {
            if (i >= preA.Length)
            {
                return -1;
            }
            if (i >= preB.Length)
            {
                return 1;
            }
            bool numA = long.TryParse(preA[i], out long na);
            bool numB = long.TryParse(preB[i], out long nb);
            int cmp = numA && numB
                ? na.CompareTo(nb)
                : string.Compare(preA[i], preB[i], StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
            {
                return cmp > 0 ? 1 : -1;
            }
        }
        return 0;
    }


    private static string NormalizeTag(string? text)
    {
        string value = (text ?? "").Trim();
        if (value.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            && value.Length > 1 && char.IsDigit(value[1]))
        {
            value = value[1..];
        }
        int plus = value.IndexOf('+');
        return plus >= 0 ? value[..plus] : value;
    }


    private static bool TryParseVersion(string? text, out long[] core, out string[] prerelease)
    {
        core = Array.Empty<long>();
        prerelease = Array.Empty<string>();
        string value = NormalizeTag(text);
        if (value.Length == 0)
        {
            return false;
        }
        string coreText = value;
        int dash = value.IndexOf('-');
        if (dash >= 0)
        {
            coreText = value[..dash];
            // 空預覽段（"1.2-"、"1.2-a..b"）視為垃圾版本，不可解析。
            prerelease = value[(dash + 1)..].Split('.');
            if (prerelease.Any(p => p.Length == 0))
            {
                prerelease = Array.Empty<string>();
                return false;
            }
        }
        // 空核心段（"1..2"、".1"、"1."）同樣不可解析。
        string[] parts = coreText.Split('.');
        if (parts.Length == 0 || parts.Any(p => p.Length == 0))
        {
            return false;
        }
        var numbers = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], NumberStyles.None,
                    CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }
        core = numbers;
        return true;
    }


    /// <summary>版本字串是否可解析（漢化 manifest 驗證 version 用，避免垃圾版本繞過降版保護）。</summary>
    internal static bool IsParsableVersion(string? text)
        => TryParseVersion(text, out _, out _);


    /// <summary>清掉舊的更新暫存（保留指定 tag 與最近一份備份所在目錄由呼叫端決定）。</summary>
    public static void CleanupOldUpdates(string? keepTag = null)
    {
        try
        {
            if (!Directory.Exists(UpdatesRoot))
            {
                return;
            }
            foreach (string dir in Directory.GetDirectories(UpdatesRoot))
            {
                if (keepTag is not null && string.Equals(Path.GetFileName(dir),
                        SanitizeFolderName(keepTag), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // 正在使用或被鎖就留著，下次再清
                }
            }
        }
        catch
        {
        }
    }


    private static string SanitizeFolderName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        string result = sb.ToString().Trim('.', ' ');
        return result.Length == 0 ? "unknown" : result;
    }


    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }


    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        string[] units = { "KB", "MB", "GB" };
        double value = bytes;
        int unit = -1;
        do
        {
            value /= 1024;
            unit++;
        }
        while (value >= 1024 && unit < units.Length - 1);
        return $"{value:0.0} {units[unit]}";
    }

    #endregion

}
