using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第十階段（子任務 B）：依「選定路線的出口」產生 HttpClient 的工廠。
///
/// 設計紀律：
///  - 每次呼叫都新建 handler/client，設定或路線一改，下一個新請求立即生效；
///    已在下載中的請求持有自己的 client，不會被中途換線（換線只發生在
///    檔案邊界，見 GameUpdateService.DownloadFileResumableAsync 的候選迴圈）。
///  - 出口三種：直連（UseProxy=false，真直連不理系統代理）／跟隨系統
///    （HttpClient.DefaultProxy，含 PAC）／自訂 proxy（HTTP 或 SOCKS5，
///    可帶帳密 http://user:pass@host:port、socks5://user:pass@host:port）。
///  - bypass：localhost／區網（private IP、*.local）永遠不走 proxy，
///    另加使用者 AppSettings.ProxyBypass 每行一個 pattern
///    （exact host、*.example.com、10.0.0.0/8 CIDR、&lt;local&gt;）。
///  - 不內建任何公開 proxy 清單（規劃研究 5：竊聽/竄改/失效風險），
///    自訂清單留空就是沒有。補丁完整性底線仍是既有 SHA256 校驗，
///    本工廠不做任何憑證放寬（不碰 ServerCertificateCustomValidationCallback）。
/// </summary>
public static class RouteHttpClientFactory
{
    /// <summary>stage12：User-Agent 版本讀組件版本，不再寫死舊版號。
    /// 格式 DBOZeroUpdater/&lt;AssemblyVersion&gt;；讀不到時 0.0.0（不假裝某個舊版）。</summary>
    internal static string UserAgentValue { get; } = BuildUserAgentValue();

    private static string BuildUserAgentValue()
    {
        try
        {
            Version? v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v != null) return "DBOZeroUpdater/" + v.ToString(3);
        }
        catch { }
        return "DBOZeroUpdater/0.0.0";
    }

    /// <summary>依路線出口建 client。timeout=null 表示無限（下載靠停滯看門狗，與 NetClient 既有語義一致）。
    /// stage12：關閉自動重定向，改由 ValidatingRedirectHandler 手動跟隨並逐跳驗證
    /// （scheme 不降級、不得跳進內網、不得帶 userinfo），擋 302 把補丁請求導去內網/降級 http。</summary>
    public static HttpClient Create(RouteCandidate route, TimeSpan? timeout = null, bool decompression = false)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
        };
        if (decompression)
            handler.AutomaticDecompression = DecompressionMethods.All;
        ApplyExit(handler, route);
        var http = new HttpClient(new ValidatingRedirectHandler(handler));
        http.Timeout = timeout ?? System.Threading.Timeout.InfiniteTimeSpan;
        try { http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentValue); } catch { }
        return http;
    }

    /// <summary>剝除 URL 的 userinfo（帳密），回 scheme://authority/path?query。
    /// 鏡像基址入 route Id / route-cache 前先過這裡，密碼不進快取與釘住設定。</summary>
    internal static string StripUserInfo(string? url)
    {
        string s = (url ?? "").Trim();
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return s;
        if (string.IsNullOrEmpty(uri.UserInfo)) return s;
        return new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString().TrimEnd('/');
    }

    /// <summary>
    /// 手動重定向驗證（stage12）：最多 5 跳；每跳目標必須
    ///  - scheme 為 http/https，且原請求是 https 時不得降級 http；
    ///  - 不帶 userinfo；
    ///  - host 不是內網/本機（localhost/127./10./172.16-31/192.168./::1/ULA/link-local/CGNAT），
    ///    除非原請求本身就指向同一個內網 host（使用者自訂本機端點的既有情境不弄壞）。
    /// 官方 rendernyx 與鏡像（已限 https、見 RouteOptimizationService）皆為公開 host，
    /// 正常 302 到公開 CDN 不受影響。跨 host 時移除 Authorization。
    /// </summary>
    private sealed class ValidatingRedirectHandler : DelegatingHandler
    {
        private const int MaxRedirects = 5;

        public ValidatingRedirectHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri? original = request.RequestUri;
            HttpRequestMessage current = request;
            byte[]? bufferedContent = null;
            bool contentBuffered = false;

            for (int hop = 0; ; hop++)
            {
                ValidateRequestUri(current.RequestUri, original, isRedirect: hop > 0);
                HttpResponseMessage response = await base.SendAsync(current, cancellationToken)
                    .ConfigureAwait(false);
                int status = (int)response.StatusCode;
                bool isRedirect = status is 301 or 302 or 303 or 307 or 308;
                Uri? location = response.Headers.Location;
                if (!isRedirect || location == null)
                    return response;
                if (hop >= MaxRedirects)
                {
                    response.Dispose();
                    throw new HttpRequestException("too many redirects");
                }
                Uri target = location.IsAbsoluteUri
                    ? location
                    : new Uri(current.RequestUri!, location);
                try
                {
                    ValidateRequestUri(target, original, isRedirect: true);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }

                // 303 一律改 GET；301/302 的 POST 依慣例改 GET；307/308 保留方法與內容。
                bool toGet = status == 303
                    || ((status == 301 || status == 302) && current.Method == HttpMethod.Post);
                var next = new HttpRequestMessage(toGet ? HttpMethod.Get : current.Method, target);
                foreach (var header in current.Headers)
                {
                    if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(target.Host, current.RequestUri?.Host, StringComparison.OrdinalIgnoreCase))
                        continue;
                    next.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                if (!toGet && current.Content != null)
                {
                    if (!contentBuffered)
                    {
                        bufferedContent = await current.Content.ReadAsByteArrayAsync(cancellationToken)
                            .ConfigureAwait(false);
                        contentBuffered = true;
                    }
                    var content = new ByteArrayContent(bufferedContent ?? Array.Empty<byte>());
                    foreach (var header in current.Content.Headers)
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    next.Content = content;
                }
                response.Dispose();
                if (!ReferenceEquals(current, request)) current.Dispose();
                current = next;
            }
        }

        private static void ValidateRequestUri(Uri? uri, Uri? original, bool isRedirect)
        {
            if (uri == null || !uri.IsAbsoluteUri)
                throw new HttpRequestException("invalid request url");
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("blocked url scheme: " + uri.Scheme);
            if (string.IsNullOrEmpty(uri.Host))
                throw new HttpRequestException("blocked url without host");
            if (!isRedirect) return;
            // 以下只驗重定向目標：初始 URL 是呼叫端/使用者明確給的（含自訂本機端點），不擋。
            if (original != null && original.Scheme == Uri.UriSchemeHttps
                && uri.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("blocked https->http redirect downgrade to " + uri.Host);
            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw new HttpRequestException("blocked redirect with userinfo to " + uri.Host);
            if (IsLocalOrPrivateHost(uri.Host)
                && !(original != null
                     && string.Equals(original.Host, uri.Host, StringComparison.OrdinalIgnoreCase)))
                throw new HttpRequestException("blocked redirect to private host " + uri.Host);
        }
    }

    /// <summary>
    /// 用目前已選定路線的出口建 client（不觸發探測；尚未選線時用
    /// RouteOptimizationService 的同步預設出口）。給非 rendernyx 的一般請求
    /// （自訂公告、線上背景圖）用：出口跟隨加速路線，來源不重寫。
    /// </summary>
    public static HttpClient CreateForCurrentExit(TimeSpan? timeout = null, bool decompression = false)
        => Create(RouteOptimizationService.CurrentOrDefaultRoute(), timeout, decompression);

    private static void ApplyExit(HttpClientHandler handler, RouteCandidate route)
    {
        switch (route.Exit)
        {
            case RouteExitKind.Direct:
                handler.UseProxy = false;
                handler.Proxy = null;
                break;
            case RouteExitKind.System:
                handler.UseProxy = true;
                // 包一層 bypass：DefaultProxy 本身已處理系統 bypass 清單，
                // 這裡再保證 localhost/區網/使用者 pattern 不走 proxy。
                handler.Proxy = new BypassAwareProxy(HttpClient.DefaultProxy, BypassPatterns());
                break;
            case RouteExitKind.CustomProxy:
                handler.UseProxy = true;
                handler.Proxy = new BypassAwareProxy(BuildWebProxy(route.ProxyUrl), BypassPatterns());
                break;
        }
    }

    /// <summary>把自訂 proxy 位址（含帳密）轉成 WebProxy；帳密從 URL 拆出放 Credentials，不留在位址裡。</summary>
    internal static WebProxy BuildWebProxy(string? proxyUrl)
    {
        string normalized = NormalizeProxyUrl(proxyUrl) ?? "";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            throw new ArgumentException("invalid proxy url: " + MaskProxyUrl(proxyUrl));
        var address = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        var proxy = new WebProxy(address)
        {
            BypassProxyOnLocal = true,
        };
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            string userInfo = Uri.UnescapeDataString(uri.UserInfo);
            int colon = userInfo.IndexOf(':');
            string user = colon >= 0 ? userInfo.Substring(0, colon) : userInfo;
            string pass = colon >= 0 ? userInfo.Substring(colon + 1) : "";
            proxy.Credentials = new NetworkCredential(user, pass);
        }
        return proxy;
    }

    /// <summary>
    /// 正規化 proxy 位址：沒寫 scheme 補 http://；只接受 http/https/socks5/socks4，
    /// 其他 scheme 或解析失敗回 null（呼叫端把該行視為無效並跳過，不盲用）。
    /// </summary>
    public static string? NormalizeProxyUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (!s.Contains("://")) s = "http://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        string scheme = uri.Scheme.ToLowerInvariant();
        if (scheme != "http" && scheme != "https" && scheme != "socks5" && scheme != "socks4")
            return null;
        if (string.IsNullOrEmpty(uri.Host)) return null;
        return s;
    }

    /// <summary>顯示用遮罩：proxy 位址含帳密時只顯示 scheme://host:port，密碼永遠不進 UI/log。</summary>
    public static string MaskProxyUrl(string? proxyUrl)
    {
        string? n = NormalizeProxyUrl(proxyUrl);
        if (n == null) return "";
        if (!Uri.TryCreate(n, UriKind.Absolute, out var uri)) return "";
        string auth = string.IsNullOrEmpty(uri.UserInfo) ? "" : "***@";
        return uri.Scheme + "://" + auth + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);
    }

    /// <summary>系統目前對官方端點實際會用的 proxy（null = 系統也是直連）。</summary>
    public static string? SystemProxyForOfficial()
    {
        try
        {
            var target = new Uri(DboEndpoints.Base);
            if (HttpClient.DefaultProxy.IsBypassed(target)) return null;
            Uri? via = HttpClient.DefaultProxy.GetProxy(target);
            if (via == null) return null;
            if (string.Equals(via.Host, target.Host, StringComparison.OrdinalIgnoreCase)
                && via.Port == target.Port)
                return null; // GetProxy 回原址 = 直連
            return via.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>使用者 bypass pattern 清單（每行一個，# 開頭為註解）。</summary>
    internal static List<string> BypassPatterns()
    {
        var list = new List<string>();
        string raw = AppSettings.Current.ProxyBypass ?? "";
        foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string p = line.Trim();
            if (p.Length == 0 || p.StartsWith("#")) continue;
            list.Add(p.ToLowerInvariant());
        }
        return list;
    }

    /// <summary>localhost／區網判斷：永遠 bypass，不受使用者 pattern 影響。</summary>
    internal static bool IsLocalOrPrivateHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return true;
        string h = host.Trim().Trim('[', ']').ToLowerInvariant();
        if (h == "localhost" || h.EndsWith(".local")) return true;
        if (!IPAddress.TryParse(h, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            byte[] b6 = ip.GetAddressBytes();
            // fc00::/7 unique-local（含 fd00::/8，IsIPv6SiteLocal 只涵蓋已廢棄的 fec0::/10）
            return (b6[0] & 0xFE) == 0xFC;
        }
        byte[] b = ip.GetAddressBytes();
        return b[0] == 0
            || b[0] == 10
            || b[0] == 127
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127); // 100.64.0.0/10 CGNAT
    }

    internal static bool MatchesBypass(Uri uri, IReadOnlyList<string> patterns)
    {
        if (IsLocalOrPrivateHost(uri.Host)) return true;
        string host = uri.Host.ToLowerInvariant();
        foreach (string p in patterns)
        {
            if (p == "<local>")
            {
                if (!host.Contains('.')) return true;
                continue;
            }
            if (p.Contains('/'))
            {
                if (MatchesCidr(uri.Host, p)) return true;
                continue;
            }
            string pattern = p;
            // pattern 可帶 scheme 或 port，只取 host 部分比對
            int schemeIdx = pattern.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0) pattern = pattern.Substring(schemeIdx + 3);
            int slash = pattern.IndexOf('/');
            if (slash >= 0) pattern = pattern.Substring(0, slash);
            int colon = pattern.LastIndexOf(':');
            if (colon > 0 && pattern.IndexOf(':') == colon) pattern = pattern.Substring(0, colon);
            if (pattern.StartsWith("*."))
            {
                string suffix = pattern.Substring(1); // .example.com
                if (host.EndsWith(suffix, StringComparison.Ordinal)) return true;
            }
            else if (string.Equals(host, pattern, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesCidr(string host, string cidr)
    {
        try
        {
            string[] parts = cidr.Split('/');
            if (parts.Length != 2) return false;
            if (!IPAddress.TryParse(host, out var ip)) return false;
            if (!IPAddress.TryParse(parts[0], out var network)) return false;
            if (!int.TryParse(parts[1], out int prefix)) return false;
            byte[] a = ip.GetAddressBytes();
            byte[] n = network.GetAddressBytes();
            if (a.Length != n.Length || prefix < 0 || prefix > a.Length * 8) return false;
            for (int i = 0; i < a.Length; i++)
            {
                int bits = Math.Min(8, Math.Max(0, prefix - i * 8));
                if (bits == 0) break;
                int mask = (0xFF << (8 - bits)) & 0xFF;
                if ((a[i] & mask) != (n[i] & mask)) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// IWebProxy 包裝：bypass 命中回原址（=直連），否則交給內層 proxy。
    /// 系統出口包 DefaultProxy（保留 PAC 逐 host 判斷），自訂出口包 WebProxy。
    /// </summary>
    private sealed class BypassAwareProxy : IWebProxy
    {
        private readonly IWebProxy _inner;
        private readonly IReadOnlyList<string> _patterns;

        public BypassAwareProxy(IWebProxy inner, IReadOnlyList<string> patterns)
        {
            _inner = inner;
            _patterns = patterns;
        }

        public ICredentials? Credentials
        {
            get => _inner.Credentials;
            set => _inner.Credentials = value;
        }

        public Uri? GetProxy(Uri destination)
        {
            if (MatchesBypass(destination, _patterns)) return destination;
            return _inner.GetProxy(destination);
        }

        public bool IsBypassed(Uri host)
        {
            if (MatchesBypass(host, _patterns)) return true;
            return _inner.IsBypassed(host);
        }
    }
}
