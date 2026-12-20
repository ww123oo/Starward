using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>SWF 內抽出的一張圖片。</summary>
public sealed class SwfExtractedImage
{
    /// <summary>SWF character id。</summary>
    public int CharacterId { get; init; }

    /// <summary>來源 tag 代碼：21/35/90 = JPEG 系，20/36 = Lossless 系。</summary>
    public int TagCode { get; init; }

    /// <summary>"jpeg" 或 "lossless"。</summary>
    public string Kind { get; init; } = "";

    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>存檔後的大小（bytes）。</summary>
    public long FileSizeBytes { get; init; }

    /// <summary>存檔完整路徑（背景資料夾內，圖庫／切換器可直接用）。</summary>
    public string LocalPath { get; init; } = "";

    /// <summary>是否為最大張（面積最大；同面積取檔案較大者）。自動當背景用這張。</summary>
    public bool IsLargest { get; init; }

    /// <summary>JPEG3/4 帶 alpha 通道但存成 .jpg 時 alpha 被捨棄（無 JPEG 解碼器可合成）。</summary>
    public bool AlphaIgnored { get; init; }
}


/// <summary>抽圖結果。失敗一律帶誠實原因，不丟例外給 UI。</summary>
public sealed class SwfExtractResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<SwfExtractedImage> Images { get; init; } = Array.Empty<SwfExtractedImage>();

    /// <summary>最大張（無圖時 null）。</summary>
    public SwfExtractedImage? Largest => Images.FirstOrDefault(i => i.IsLargest);

    /// <summary>舞台尺寸（px，twips/20）。解析失敗時 0。</summary>
    public int StageWidth { get; init; }
    public int StageHeight { get; init; }

    /// <summary>SWF 標頭 frame rate（fps）與總幀數。</summary>
    public double FrameRate { get; init; }
    public int FrameCount { get; init; }

    /// <summary>SWF 版本與壓縮型式（"FWS"/"CWS"/"ZWS"）。</summary>
    public int SwfVersion { get; init; }
    public string Compression { get; init; } = "";

    public static SwfExtractResult Fail(string message) => new() { Success = false, Message = message };
}


/// <summary>動畫轉幀選項。值由上層從 AppSettings 讀出後傳入（本服務不直接讀新設定欄位）。</summary>
public sealed class SwfAnimationOptions
{
    /// <summary>Ruffle Exporter exe 路徑（留空 = 自動找 ConfigDir\ruffle-exporter\ 與 exe 旁同名資料夾）。</summary>
    public string ExporterPath { get; set; } = "";

    /// <summary>Exporter 下載包（zip）網址。留空 = 未設定，不內建任何預設網址。</summary>
    public string ExporterDownloadUrl { get; set; } = "";

    /// <summary>
    /// 下載包預期 SHA256（64 位 hex，必填）。stage12：留空或格式不對
    /// 一律不下載、不解壓、不執行（SWF 動畫背景需先填 hash 才能下載元件）。
    /// </summary>
    public string ExporterDownloadSha256 { get; set; } = "";

    /// <summary>幀數上限（防長動畫吃爆磁碟）。</summary>
    public int MaxFrames { get; set; } = 600;

    /// <summary>輸出寬度上限（px）；高度依舞台比例由 exporter 決定。</summary>
    public int MaxWidth { get; set; } = 1920;

    /// <summary>子程序逾時（秒）。</summary>
    public int TimeoutSeconds { get; set; } = 180;
}


/// <summary>動畫轉幀結果：幀目錄 + 幀清單 + fps，交既有圖序列播放（MainView 定時切圖）。</summary>
public sealed class SwfAnimationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";

    /// <summary>幀序列目錄（快取目錄）。</summary>
    public string FrameDirectory { get; init; } = "";

    /// <summary>幀檔完整路徑（依檔名排序）。</summary>
    public IReadOnlyList<string> FrameFiles { get; init; } = Array.Empty<string>();

    public double Fps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>是否直接命中快取（未重跑 exporter）。</summary>
    public bool FromCache { get; init; }

    public static SwfAnimationResult Fail(string message) => new() { Success = false, Message = message };
}


/// <summary>
/// 第十階段子任務 A：SWF 背景服務層（不碰 UI、不改 MainView/AppSettings/DboStrings 本體，
/// 整合方式見同目錄 INTEGRATION.md）。
///
/// 方案 A 抽圖（純 C#，不加新套件）：
///   解析 FWS（未壓縮）/ CWS（zlib，System.IO.Compression.ZLibStream）；
///   ZWS（LZMA）BCL 無解碼器，誠實回不支援，不假裝。
///   抽 DefineBitsJPEG2(21)/JPEG3(35)/JPEG4(90) 直接存 .jpg；
///   DefineBitsLossless(20)/Lossless2(36) 解像素後手寫 PNG encoder 存 .png
///   （專案無 System.Drawing 引用可查——stage9 是 overlay 無 csproj，故不用它）。
///   存進 DboPathService.BackgroundDirectory 頂層，設定頁切換器與圖庫都看得到。
///
/// 方案 B 動畫（Ruffle Exporter 離線轉幀，執行期不帶 Ruffle）：
///   exporter 是可選元件：路徑可設定、下載包網址可設定（不內建假網址，空 = 提示未設定）。
///   子程序隔離（無 shell、隔離工作目錄、SWF 複製進隔離目錄）+ 逾時 + 取消 + 幀數/寬度上限。
///   快取鍵 = SWF 內容 SHA256 + 幀數 + 寬度，命中直接回幀目錄。
///   exporter 不存在時誠實降級（提示裝元件或改用抽圖），不假裝能播。
///
/// 安全邊界（誠實說明）：SWF 等於可執行 ActionScript。抽圖路線完全不執行 SWF 內容；
/// 轉幀路線會在子程序裡執行它。exporter CLI 是否有「關 script access / 禁外部 URL」
/// 參數未實機確認（見 INTEGRATION.md），本服務不編造參數，只用規劃查證過的
/// --frames/--width/--force-play 保守參數 + 程序隔離；網路存取無法在程序層封鎖，
/// 使用者應只轉自己信任來源的 SWF（例如遊戲解包檔）。
/// </summary>
public sealed class SwfBackgroundService
{
    /// <summary>SWF 檔大小上限（64 MB）。背景 SWF 不需要更大，擋住誤選。</summary>
    public const long MaxSwfBytes = 64L * 1024 * 1024;

    /// <summary>解壓後 body 上限（256 MB），防 zip bomb 型壞檔。</summary>
    public const long MaxDecompressedBytes = 256L * 1024 * 1024;

    /// <summary>單檔最多抽幾張（超過的略過並在訊息註明）。</summary>
    public const int MaxImages = 512;

    /// <summary>單張邊長上限（px）。</summary>
    public const int MaxDimension = 8192;

    /// <summary>單張像素上限（解析階段套用；lossless 原有 64M 上限一併沿用）。</summary>
    public const long MaxImagePixels = 64L * 1024 * 1024;

    /// <summary>
    /// 全部圖片總像素上限（解析階段累計，stage12）：超過的圖在解析時就略過，
    /// 不先把像素全解進記憶體等存檔階段才擋。64M px ≈ RGBA 256 MB 上限。
    /// </summary>
    public const long MaxTotalPixels = 64L * 1024 * 1024;

    // stage12（審查 6）：exporter 下載/解壓上限（zip bomb 防護）。
    private const long MaxExporterDownloadBytes = 256L * 1024 * 1024;
    private const long MaxExporterExtractedBytes = 512L * 1024 * 1024;
    private const int MaxExporterEntries = 2000;

    private readonly string _backgroundDirectory;

    public SwfBackgroundService() : this(new DboPathService().BackgroundDirectory)
    {
    }

    public SwfBackgroundService(string backgroundDirectory)
    {
        _backgroundDirectory = backgroundDirectory;
    }

    /// <summary>抽圖存檔目錄（與既有自訂背景相同）。</summary>
    public string BackgroundDirectory => _backgroundDirectory;

    /// <summary>幀序列快取根目錄。</summary>
    public static string FrameCacheDirectory => Path.Combine(AppSettings.ConfigDir, "swf_cache");

    /// <summary>exporter 預設安裝目錄（下載包解壓到這裡）。</summary>
    public static string ExporterDirectory => Path.Combine(AppSettings.ConfigDir, "ruffle-exporter");


    // ================= 方案 A：抽圖 =================

    /// <summary>抽圖（背景執行緒跑，避免卡 UI）。</summary>
    public Task<SwfExtractResult> ExtractImagesAsync(string? swfPath, CancellationToken cancellationToken = default)
        => Task.Run(() => ExtractImages(swfPath, cancellationToken), cancellationToken);


    /// <summary>
    /// 解析 SWF 並把內嵌圖片存進背景資料夾，回傳清單（最大張已標記）。
    /// 壞檔／不支援一律 Success=false + 誠實原因；單張圖壞掉只略過該張並計入訊息。
    /// </summary>
    public SwfExtractResult ExtractImages(string? swfPath, CancellationToken cancellationToken = default)
    {
        string path = (swfPath ?? "").Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            return SwfExtractResult.Fail(DboStrings.Get(DboStrings.Keys.SwfFileNotFound));
        }
        if (!string.Equals(Path.GetExtension(path), ".swf", StringComparison.OrdinalIgnoreCase))
        {
            return SwfExtractResult.Fail(
                DboStrings.Format(DboStrings.Keys.SwfNotSwfExtension, Path.GetExtension(path)));
        }

        SwfDocument doc;
        try
        {
            // stage12（審查 16）：先查檔案大小、串流計數讀取，>64MB 不 ReadAllBytes。
            doc = ParseSwf(ReadSwfFileCapped(path));
        }
        catch (SwfParseException ex)
        {
            return SwfExtractResult.Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return SwfExtractResult.Fail(DboStrings.Get(DboStrings.Keys.SwfExtractCancelled));
        }
        catch (Exception ex)
        {
            return SwfExtractResult.Fail(DboStrings.Format(DboStrings.Keys.SwfExtractFailed, ex.Message));
        }

        if (doc.Images.Count == 0)
        {
            return new SwfExtractResult
            {
                Success = false,
                Message = DboStrings.Get(DboStrings.Keys.SwfNoImages),
                StageWidth = doc.StageWidth,
                StageHeight = doc.StageHeight,
                FrameRate = doc.FrameRate,
                FrameCount = doc.FrameCount,
                SwfVersion = doc.Version,
                Compression = doc.Compression,
            };
        }

        try
        {
            Directory.CreateDirectory(_backgroundDirectory);
            string hash8 = Convert.ToHexString(SHA256.HashData(doc.RawFileBytes))[..8].ToLowerInvariant();
            string baseName = SanitizeFileName(Path.GetFileNameWithoutExtension(path));
            if (baseName.Length == 0) baseName = "swf";
            if (baseName.Length > 32) baseName = baseName[..32];

            var saved = new List<SwfExtractedImage>();
            int skipped = doc.SkippedImages;
            foreach (var img in doc.Images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (saved.Count >= MaxImages)
                {
                    skipped++;
                    continue;
                }
                try
                {
                    string ext = img.Kind == "jpeg" ? ".jpg" : ".png";
                    string fileName = $"swf_{hash8}_{baseName}_id{img.CharacterId}_{img.Width}x{img.Height}{ext}";
                    string dest = Path.Combine(_backgroundDirectory, fileName);
                    byte[] bytes = img.Kind == "jpeg" ? img.JpegBytes! : EncodePng(img);
                    File.WriteAllBytes(dest, bytes);
                    saved.Add(new SwfExtractedImage
                    {
                        CharacterId = img.CharacterId,
                        TagCode = img.TagCode,
                        Kind = img.Kind,
                        Width = img.Width,
                        Height = img.Height,
                        FileSizeBytes = bytes.LongLength,
                        LocalPath = dest,
                        AlphaIgnored = img.AlphaIgnored,
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    skipped++;
                }
            }

            if (saved.Count == 0)
            {
                return SwfExtractResult.Fail(DboStrings.Get(DboStrings.Keys.SwfNoImagesExtractable));
            }

            // 標記最大張：面積最大，同面積取檔案較大者。
            var largest = saved
                .OrderByDescending(i => (long)i.Width * i.Height)
                .ThenByDescending(i => i.FileSizeBytes)
                .First();
            var final = saved.Select(i => i == largest
                ? new SwfExtractedImage
                {
                    CharacterId = i.CharacterId,
                    TagCode = i.TagCode,
                    Kind = i.Kind,
                    Width = i.Width,
                    Height = i.Height,
                    FileSizeBytes = i.FileSizeBytes,
                    LocalPath = i.LocalPath,
                    IsLargest = true,
                    AlphaIgnored = i.AlphaIgnored,
                }
                : i).ToList();

            string message = DboStrings.Format(DboStrings.Keys.SwfExtracted,
                final.Count, largest.Width, largest.Height);
            if (skipped > 0)
            {
                message += " " + DboStrings.Format(DboStrings.Keys.SwfExtractSkipped, skipped);
            }
            if (final.Any(i => i.AlphaIgnored))
            {
                message += " " + DboStrings.Get(DboStrings.Keys.SwfJpegAlphaIgnored);
            }

            return new SwfExtractResult
            {
                Success = true,
                Message = message,
                Images = final,
                StageWidth = doc.StageWidth,
                StageHeight = doc.StageHeight,
                FrameRate = doc.FrameRate,
                FrameCount = doc.FrameCount,
                SwfVersion = doc.Version,
                Compression = doc.Compression,
            };
        }
        catch (OperationCanceledException)
        {
            return SwfExtractResult.Fail(DboStrings.Get(DboStrings.Keys.SwfExtractCancelled));
        }
        catch (Exception ex)
        {
            return SwfExtractResult.Fail(DboStrings.Format(DboStrings.Keys.SwfExtractFailed, ex.Message));
        }
    }


    // ---------- SWF 解析（純函數，邏輯與 Python 驗證腳本對齊，見 INTEGRATION.md 實測） ----------

    private sealed class SwfParseException : Exception
    {
        public SwfParseException(string message) : base(message) { }
    }

    private sealed class SwfRawImage
    {
        public int CharacterId;
        public int TagCode;
        public string Kind = "";
        public int Width;
        public int Height;
        public bool AlphaIgnored;

        /// <summary>jpeg 時的完整 JPEG bytes（已正規化）。</summary>
        public byte[]? JpegBytes;

        /// <summary>lossless 時的 RGBA 像素（每像素 4 bytes，R,G,B,A 順序）。</summary>
        public byte[]? RgbaPixels;
    }

    private sealed class SwfDocument
    {
        public byte[] RawFileBytes = Array.Empty<byte>();
        public int Version;
        public string Compression = "";
        public int StageWidth;
        public int StageHeight;
        public double FrameRate;
        public int FrameCount;
        public List<SwfRawImage> Images = new();
        /// <summary>解析階段因圖片數/總像素上限略過的張數（訊息要誠實計入）。</summary>
        public int SkippedImages;
    }


    /// <summary>
    /// 讀 SWF 檔（stage12）：先以 FileInfo 查大小，超過 MaxSwfBytes 直接擲
    /// SwfParseException 不讀內容；讀取本身也串流計數，防查完大小後檔案被換大。
    /// </summary>
    private static byte[] ReadSwfFileCapped(string path)
    {
        long length = new FileInfo(path).Length;
        if (length > MaxSwfBytes)
        {
            throw new SwfParseException(DboStrings.Format(
                DboStrings.Keys.SwfTooLarge, length / 1024 / 1024, MaxSwfBytes / 1024 / 1024));
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 81920);
        using var output = new MemoryStream((int)Math.Min(length, MaxSwfBytes));
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > MaxSwfBytes)
            {
                throw new SwfParseException(DboStrings.Format(
                    DboStrings.Keys.SwfTooLarge,
                    (output.Length + read) / 1024 / 1024, MaxSwfBytes / 1024 / 1024));
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }


    /// <summary>只讀標頭（舞台/幀率/幀數），轉幀前用；壞檔丟 SwfParseException（訊息已在地化）。</summary>
    private static SwfDocument ParseSwfHeaderOnly(byte[] raw) => ParseSwf(raw, images: false);


    private static SwfDocument ParseSwf(byte[] raw, bool images = true)
    {
        if (raw.LongLength > MaxSwfBytes)
        {
            throw new SwfParseException(DboStrings.Format(
                DboStrings.Keys.SwfTooLarge, raw.LongLength / 1024 / 1024, MaxSwfBytes / 1024 / 1024));
        }
        if (raw.Length < 8)
        {
            throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfNotSwf));
        }

        string sig = Encoding.ASCII.GetString(raw, 0, 3);
        int version = raw[3];
        uint declaredLength = ReadU32(raw, 4);

        byte[] body;
        switch (sig)
        {
            case "FWS":
                body = raw.AsSpan(8).ToArray();
                break;
            case "CWS":
                body = InflateZlib(raw.AsSpan(8).ToArray(), MaxDecompressedBytes)
                    ?? throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfCorruptZlib));
                break;
            case "ZWS":
                // LZMA 壓縮的 SWF（SWF 13+）：BCL 無 LZMA 解碼器，不加套件就誠實不支援。
                throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfZwsUnsupported));
            default:
                throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfNotSwf));
        }

        // 宣告長度含 8 bytes 標頭；對不上不直接判死（有些工具寫錯），只當參考。
        _ = declaredLength;

        if (body.Length < 5)
        {
            throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfCorruptTruncated));
        }

        // RECT：5-bit Nbits + 4 個有號欄位（Xmin,Xmax,Ymin,Ymax，twips）。
        int nbits = body[0] >> 3;
        int rectBytes = (5 + 4 * nbits + 7) / 8;
        if (nbits == 0 || body.Length < rectBytes + 4)
        {
            throw new SwfParseException(DboStrings.Get(DboStrings.Keys.SwfCorruptTruncated));
        }
        int bitPos = 5;
        int xmin = ReadSignedBits(body, ref bitPos, nbits);
        int xmax = ReadSignedBits(body, ref bitPos, nbits);
        int ymin = ReadSignedBits(body, ref bitPos, nbits);
        int ymax = ReadSignedBits(body, ref bitPos, nbits);

        int off = rectBytes;
        int frameRateRaw = ReadU16(body, off);
        int frameCount = ReadU16(body, off + 2);
        off += 4;

        var doc = new SwfDocument
        {
            RawFileBytes = raw,
            Version = version,
            Compression = sig,
            StageWidth = Math.Max(0, (xmax - xmin) / 20),
            StageHeight = Math.Max(0, (ymax - ymin) / 20),
            FrameRate = frameRateRaw / 256.0,
            FrameCount = frameCount,
        };
        if (!images)
        {
            return doc;
        }

        byte[]? jpegTables = null;
        var pendingJpeg = new List<(SwfRawImage Img, byte[] Data)>();
        // stage12（審查 16）：圖片數與總像素在解析階段就套上限。
        long totalPixels = 0;

        while (off + 2 <= body.Length)
        {
            int header = ReadU16(body, off);
            off += 2;
            int code = header >> 6;
            long length = header & 0x3F;
            if (length == 0x3F)
            {
                if (off + 4 > body.Length) break;
                length = ReadU32(body, off);
                off += 4;
            }
            if (length < 0 || off + length > body.Length)
            {
                // tag 長度超出檔案：截斷壞檔，已抽到的先保留，停在這裡。
                break;
            }
            var data = body.AsSpan(off, (int)length).ToArray();
            off += (int)length;

            if (code == 0)
            {
                break; // End tag
            }

            try
            {
                switch (code)
                {
                    case 8: // JPEGTables：全域量化/Huffman 表，供缺表的 JPEG 用
                        jpegTables = data;
                        break;
                    case 21: // DefineBitsJPEG2
                    case 35: // DefineBitsJPEG3（JPEG + zlib alpha）
                    case 90: // DefineBitsJPEG4（多 2 bytes deblock 參數）
                        if (doc.Images.Count + pendingJpeg.Count >= MaxImages)
                        {
                            doc.SkippedImages++;
                        }
                        else if (ParseJpegTag(code, data) is { } jpg)
                        {
                            pendingJpeg.Add(jpg);
                        }
                        break;
                    case 20: // DefineBitsLossless
                    case 36: // DefineBitsLossless2（含 alpha）
                        if (doc.Images.Count + pendingJpeg.Count >= MaxImages)
                        {
                            doc.SkippedImages++;
                        }
                        else if (ParseLosslessTag(code, data,
                                     MaxTotalPixels - totalPixels) is { } lossless)
                        {
                            totalPixels += (long)lossless.Width * lossless.Height;
                            doc.Images.Add(lossless);
                        }
                        else
                        {
                            // 壞圖或超過剩餘總像素預算：解析階段略過並計入。
                            doc.SkippedImages++;
                        }
                        break;
                }
            }
            catch (SwfParseException)
            {
                throw;
            }
            catch
            {
                // 單一 tag 壞掉只略過該圖，不讓整檔失敗。
            }
        }

        // JPEG 正規化延後到掃完所有 tag（JPEGTables 可能在 JPEG 之後才出現，罕見但要處理）。
        foreach (var (img, data) in pendingJpeg)
        {
            byte[] normalized = NormalizeJpeg(data, jpegTables);
            var dim = ReadJpegDimensions(normalized);
            if (dim == null)
            {
                continue;
            }
            img.JpegBytes = normalized;
            img.Width = dim.Value.Width;
            img.Height = dim.Value.Height;
            long pixels = (long)img.Width * img.Height;
            if (img.Width > 0 && img.Height > 0
                && img.Width <= MaxDimension && img.Height <= MaxDimension
                && pixels <= MaxImagePixels
                && totalPixels + pixels <= MaxTotalPixels
                && doc.Images.Count < MaxImages)
            {
                totalPixels += pixels;
                doc.Images.Add(img);
            }
            else
            {
                doc.SkippedImages++;
            }
        }

        doc.Images = doc.Images.OrderBy(i => i.CharacterId).ToList();
        return doc;
    }


    private static (SwfRawImage Img, byte[] Data)? ParseJpegTag(int code, byte[] data)
    {
        if (data.Length < 2)
        {
            return null;
        }
        int characterId = ReadU16(data, 0);
        byte[] jpeg;
        bool alphaIgnored = false;
        if (code == 21)
        {
            jpeg = data.AsSpan(2).ToArray();
        }
        else
        {
            if (data.Length < 6)
            {
                return null;
            }
            uint alphaOffset = ReadU32(data, 2);
            int headerSize = code == 35 ? 6 : 8; // JPEG4 多 deblock UI16
            if (headerSize + alphaOffset > data.Length)
            {
                return null;
            }
            jpeg = data.AsSpan(headerSize, (int)alphaOffset).ToArray();
            alphaIgnored = data.Length > headerSize + alphaOffset;
        }
        if (jpeg.Length < 4)
        {
            return null;
        }
        return (new SwfRawImage
        {
            CharacterId = characterId,
            TagCode = code,
            Kind = "jpeg",
            AlphaIgnored = alphaIgnored,
        }, jpeg);
    }


    /// <summary>
    /// SWF 內 JPEG 的兩個歷史怪癖：
    /// 1. 開頭多一段「SOI + 量化/Huffman 表 + EOI」前綴，之後才是完整 JPEG
    ///    （DBO loading SWF 的 JPEG3 就是這樣：574 bytes 前綴 + 68x68 圖，實測確認）。
    ///    處理：SOS 之前若先遇到 EOI 且其後緊跟 SOI，取後者起的完整 JPEG。
    /// 2. JPEG 本身缺量化表、靠 JPEGTables tag 補。處理：無 DQT 時把表段插入 SOI 之後。
    /// </summary>
    private static byte[] NormalizeJpeg(byte[] jpeg, byte[]? jpegTables)
    {
        byte[] result = jpeg;
        int secondSoi = FindSecondSoi(jpeg);
        if (secondSoi > 0)
        {
            result = jpeg.AsSpan(secondSoi).ToArray();
        }

        if (jpegTables != null && jpegTables.Length > 4 && !HasQuantTableBeforeSos(result))
        {
            // JPEGTables 內容同樣是 SOI...EOI 包裹，取中間的表段。
            int start = jpegTables[0] == 0xFF && jpegTables[1] == 0xD8 ? 2 : 0;
            int end = jpegTables.Length;
            if (end >= 2 && jpegTables[end - 2] == 0xFF && jpegTables[end - 1] == 0xD9)
            {
                end -= 2;
            }
            if (end > start && result.Length >= 2 && result[0] == 0xFF && result[1] == 0xD8)
            {
                var merged = new byte[2 + (end - start) + (result.Length - 2)];
                merged[0] = 0xFF;
                merged[1] = 0xD8;
                Array.Copy(jpegTables, start, merged, 2, end - start);
                Array.Copy(result, 2, merged, 2 + (end - start), result.Length - 2);
                result = merged;
            }
        }
        return result;
    }


    /// <summary>掃 marker：SOS 前先遇到 EOI 且後面緊跟 SOI → 回傳第二個 SOI 位置，否則 -1。</summary>
    private static int FindSecondSoi(byte[] jpeg)
    {
        int i = 0;
        while (i + 3 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF)
            {
                i++;
                continue;
            }
            byte marker = jpeg[i + 1];
            if (marker == 0xDA)
            {
                return -1; // 已進掃描資料，前面沒有怪前綴
            }
            if (marker == 0xD9)
            {
                return i + 3 < jpeg.Length && jpeg[i + 2] == 0xFF && jpeg[i + 3] == 0xD8 ? i + 2 : -1;
            }
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }
            if (marker == 0x00 || marker == 0xFF)
            {
                i++;
                continue;
            }
            int segLen = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (segLen < 2)
            {
                return -1;
            }
            i += 2 + segLen;
        }
        return -1;
    }


    private static bool HasQuantTableBeforeSos(byte[] jpeg)
    {
        int i = 0;
        while (i + 3 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF)
            {
                i++;
                continue;
            }
            byte marker = jpeg[i + 1];
            if (marker == 0xDB)
            {
                return true;
            }
            if (marker == 0xDA)
            {
                return false;
            }
            if (marker == 0xD8 || marker == 0xD9 || marker == 0x01
                || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }
            if (marker == 0x00 || marker == 0xFF)
            {
                i++;
                continue;
            }
            int segLen = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (segLen < 2)
            {
                return false;
            }
            i += 2 + segLen;
        }
        return false;
    }


    /// <summary>讀 JPEG SOF0/1/2 的寬高；讀不到回 null（該圖略過）。</summary>
    private static (int Width, int Height)? ReadJpegDimensions(byte[] jpeg)
    {
        int i = 0;
        while (i + 9 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF)
            {
                i++;
                continue;
            }
            byte marker = jpeg[i + 1];
            if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
            {
                int height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                int width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                return (width, height);
            }
            if (marker == 0xDA)
            {
                return null;
            }
            if (marker == 0xD8 || marker == 0xD9 || marker == 0x01
                || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }
            if (marker == 0x00 || marker == 0xFF)
            {
                i++;
                continue;
            }
            int segLen = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (segLen < 2)
            {
                return null;
            }
            i += 2 + segLen;
        }
        return null;
    }


    /// <summary>
    /// DefineBitsLossless / Lossless2：
    /// header = characterId UI16, format UI8 (3=調色盤, 4=15bit, 5=32bit),
    /// width UI16, height UI16, format3 再加 colorTableSize UI8（實際色數-1），
    /// 其後 zlib 壓縮像素。列以 32-bit 對齊（format3/4）。
    /// Lossless2 的 RGB 是 alpha 預乘（premultiplied），轉 PNG 前還原。
    /// 注意 palette 條目順序：Lossless 是 R,G,B；Lossless2 是 R,G,B,A（RGBA record），
    /// 而 format5 像素是 A,R,G,B——SWF 規格本身就不一致，照規格分開處理。
    /// </summary>
    private static SwfRawImage? ParseLosslessTag(int code, byte[] data, long pixelBudget)
    {
        if (data.Length < 7)
        {
            return null;
        }
        int characterId = ReadU16(data, 0);
        int format = data[2];
        int width = ReadU16(data, 3);
        int height = ReadU16(data, 5);
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
        {
            return null;
        }
        // stage12：配置 RGBA 之前先擋單張上限與剩餘總像素預算。
        if ((long)width * height > MaxImagePixels
            || (long)width * height > pixelBudget)
        {
            return null;
        }

        int off = 7;
        int colorCount = 0;
        if (format == 3)
        {
            if (data.Length < 8)
            {
                return null;
            }
            colorCount = data[7] + 1;
            off = 8;
        }
        else if (format != 4 && format != 5)
        {
            return null;
        }

        int bytesPerPixel = format == 3 ? 1 : format == 4 ? 2 : 4;
        int rowBytes = format == 5 ? width * 4 : Align4(width * bytesPerPixel);
        int paletteBytes = format == 3 ? colorCount * (code == 36 ? 4 : 3) : 0;
        long expected = (long)paletteBytes + (long)rowBytes * height;

        byte[]? raw = InflateZlib(data.AsSpan(off).ToArray(), Math.Max(expected, 1024));
        if (raw == null || raw.LongLength < expected)
        {
            return null;
        }

        var rgba = new byte[(long)width * height * 4];
        if (format == 3)
        {
            for (int y = 0; y < height; y++)
            {
                int rowStart = paletteBytes + y * rowBytes;
                for (int x = 0; x < width; x++)
                {
                    int idx = raw[rowStart + x];
                    if (idx >= colorCount) idx = colorCount - 1;
                    long dst = ((long)y * width + x) * 4;
                    if (code == 36)
                    {
                        int p = idx * 4;
                        byte a = raw[p + 3];
                        rgba[dst] = Unpremultiply(raw[p], a);
                        rgba[dst + 1] = Unpremultiply(raw[p + 1], a);
                        rgba[dst + 2] = Unpremultiply(raw[p + 2], a);
                        rgba[dst + 3] = a;
                    }
                    else
                    {
                        int p = idx * 3;
                        rgba[dst] = raw[p];
                        rgba[dst + 1] = raw[p + 1];
                        rgba[dst + 2] = raw[p + 2];
                        rgba[dst + 3] = 255;
                    }
                }
            }
        }
        else if (format == 4)
        {
            // PIX15：0RRRRRGG GGGBBBBB（big-endian UI16），5-bit 擴到 8-bit。
            for (int y = 0; y < height; y++)
            {
                int rowStart = y * rowBytes;
                for (int x = 0; x < width; x++)
                {
                    int v = (raw[rowStart + x * 2] << 8) | raw[rowStart + x * 2 + 1];
                    long dst = ((long)y * width + x) * 4;
                    rgba[dst] = Expand5((v >> 10) & 0x1F);
                    rgba[dst + 1] = Expand5((v >> 5) & 0x1F);
                    rgba[dst + 2] = Expand5(v & 0x1F);
                    rgba[dst + 3] = 255;
                }
            }
        }
        else
        {
            // format5：每像素 A,R,G,B。Lossless(20) 的 A 是保留 byte（實測恆 0xFF），
            // 一律當不透明；Lossless2(36) 的 A 是真 alpha，RGB 已預乘需還原。
            for (long i = 0; i < (long)width * height; i++)
            {
                long src = i * 4;
                long dst = i * 4;
                if (code == 36)
                {
                    byte a = raw[src];
                    rgba[dst] = Unpremultiply(raw[src + 1], a);
                    rgba[dst + 1] = Unpremultiply(raw[src + 2], a);
                    rgba[dst + 2] = Unpremultiply(raw[src + 3], a);
                    rgba[dst + 3] = a;
                }
                else
                {
                    rgba[dst] = raw[src + 1];
                    rgba[dst + 1] = raw[src + 2];
                    rgba[dst + 2] = raw[src + 3];
                    rgba[dst + 3] = 255;
                }
            }
        }

        return new SwfRawImage
        {
            CharacterId = characterId,
            TagCode = code,
            Kind = "lossless",
            Width = width,
            Height = height,
            RgbaPixels = rgba,
        };
    }


    private static int Align4(int value) => (value + 3) & ~3;

    private static byte Expand5(int v) => (byte)((v << 3) | (v >> 2));

    private static byte Unpremultiply(byte channel, byte alpha)
    {
        if (alpha == 0 || alpha == 255)
        {
            return channel;
        }
        int v = channel * 255 / alpha;
        return (byte)Math.Min(255, v);
    }


    /// <summary>zlib 解壓（有上限）；失敗或超限回 null。</summary>
    private static byte[]? InflateZlib(byte[] data, long maxBytes)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes)
                {
                    return null;
                }
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }


    // ---------- 手寫 PNG encoder（不加套件；filter 0 + zlib） ----------

    private static byte[] EncodePng(SwfRawImage img)
    {
        byte[] rgba = img.RgbaPixels!;
        bool hasAlpha = false;
        for (long i = 3; i < rgba.LongLength; i += 4)
        {
            if (rgba[i] != 255)
            {
                hasAlpha = true;
                break;
            }
        }

        int channels = hasAlpha ? 4 : 3;
        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);

        var ihdr = new byte[13];
        WriteU32BE(ihdr, 0, (uint)img.Width);
        WriteU32BE(ihdr, 4, (uint)img.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = (byte)(hasAlpha ? 6 : 2); // color type RGBA / RGB
        WritePngChunk(png, "IHDR", ihdr);

        using (var idatRaw = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatRaw, CompressionLevel.Optimal, leaveOpen: true))
            {
                var row = new byte[1 + img.Width * channels];
                for (int y = 0; y < img.Height; y++)
                {
                    row[0] = 0; // filter: None
                    long srcRow = (long)y * img.Width * 4;
                    if (hasAlpha)
                    {
                        Array.Copy(rgba, srcRow, row, 1, img.Width * 4);
                    }
                    else
                    {
                        for (int x = 0; x < img.Width; x++)
                        {
                            long src = srcRow + (long)x * 4;
                            int dst = 1 + x * 3;
                            row[dst] = rgba[src];
                            row[dst + 1] = rgba[src + 1];
                            row[dst + 2] = rgba[src + 2];
                        }
                    }
                    zlib.Write(row, 0, row.Length);
                }
            }
            WritePngChunk(png, "IDAT", idatRaw.ToArray());
        }

        WritePngChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }


    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        var header = new byte[8];
        WriteU32BE(header, 0, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, header, 4);
        output.Write(header, 0, 8);
        output.Write(data, 0, data.Length);

        uint crc = Crc32Update(0xFFFFFFFF, header.AsSpan(4, 4));
        crc = Crc32Update(crc, data) ^ 0xFFFFFFFF;
        var crcBytes = new byte[4];
        WriteU32BE(crcBytes, 0, crc);
        output.Write(crcBytes, 0, 4);
    }


    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }


    // ---------- 小工具 ----------

    private static int ReadU16(byte[] data, int off) => data[off] | (data[off + 1] << 8);

    private static uint ReadU32(byte[] data, int off)
        => (uint)(data[off] | (data[off + 1] << 8) | (data[off + 2] << 16) | (data[off + 3] << 24));

    private static void WriteU32BE(byte[] data, int off, uint value)
    {
        data[off] = (byte)(value >> 24);
        data[off + 1] = (byte)(value >> 16);
        data[off + 2] = (byte)(value >> 8);
        data[off + 3] = (byte)value;
    }

    private static int ReadSignedBits(byte[] data, ref int bitPos, int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
        {
            int byteIndex = bitPos >> 3;
            int bitIndex = 7 - (bitPos & 7);
            value = (value << 1) | ((data[byteIndex] >> bitIndex) & 1);
            bitPos++;
        }
        if (count > 0 && (value & (1 << (count - 1))) != 0)
        {
            value -= 1 << count;
        }
        return value;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString().Trim(' ', '.');
    }


    // ================= 方案 B：Ruffle Exporter 離線轉幀 =================

    private static readonly string[] ExporterExeNames =
    {
        "ruffle_exporter.exe", "ruffle-exporter.exe", "exporter.exe",
    };


    /// <summary>
    /// 找 exporter exe：設定路徑優先，其次 ConfigDir\ruffle-exporter\（下載包解壓處），
    /// 再其次 exe 旁 ruffle-exporter\。找不到回 null（呼叫端誠實降級）。
    /// </summary>
    public static string? ResolveExporterPath(string? configuredPath)
    {
        string configured = (configuredPath ?? "").Trim();
        if (configured.Length > 0)
        {
            return File.Exists(configured) ? configured : null;
        }
        foreach (string dir in new[]
        {
            ExporterDirectory,
            Path.Combine(AppContext.BaseDirectory, "ruffle-exporter"),
        })
        {
            foreach (string name in ExporterExeNames)
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }


    /// <summary>
    /// 下載 exporter 包（zip）並安裝到 ExporterDirectory。
    /// 網址未設定（空）→ 誠實回「未設定」，不內建任何預設網址。
    /// stage12（審查 6）：SHA256 必填且須為 64 位 hex，留空/格式不對
    /// 一律不下載、不解壓、不執行（行為變更：SWF 動畫背景需先填 hash）；
    /// 只接受 https（含轉址後）；下載 ≤256 MiB 串流計數；
    /// 解壓到同層 staging 目錄（檔案數/總量上限、防 zip-slip），
    /// 確認含 exporter exe 後才原子替換既有目錄，失敗保留舊版。
    /// 下載走 NetClient（與其他下載同一條 proxy/加速路線）。
    /// </summary>
    public async Task<(bool Success, string Message, string? ExporterPath)> DownloadExporterAsync(
        SwfAnimationOptions options, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string url = (options.ExporterDownloadUrl ?? "").Trim();
        if (url.Length == 0)
        {
            return (false, DboStrings.Get(DboStrings.Keys.SwfExporterDownloadNotConfigured), null);
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return (false, DboStrings.Get(DboStrings.Keys.SwfExporterDownloadUrlInvalid), null);
        }
        string expectedHash = (options.ExporterDownloadSha256 ?? "").Trim();
        if (!IsSha256Hex(expectedHash))
        {
            return (false,
                "SWF animation exporter download refused: a 64-character SHA-256 "
                + "hash of the exporter package must be configured first.",
                null);
        }

        string parentDir = Path.GetDirectoryName(
            ExporterDirectory.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)) ?? AppSettings.ConfigDir;
        string? tmpZip = null;
        string? stagingDir = null;
        string? backupDir = null;
        try
        {
            Directory.CreateDirectory(parentDir);
            tmpZip = Path.Combine(parentDir,
                ".exporter_download_" + Guid.NewGuid().ToString("N") + ".zip");
            progress?.Report(DboStrings.Get(DboStrings.Keys.SwfExporterDownloading));

            using (var http = NetClient.Create(TimeSpan.FromMinutes(10)))
            using (var response = await http.GetAsync(uri,
                       HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return (false, DboStrings.Format(DboStrings.Keys.SwfExporterDownloadHttpFailed,
                        (int)response.StatusCode), null);
                }
                if (response.RequestMessage?.RequestUri is Uri finalUri
                    && finalUri.Scheme != Uri.UriSchemeHttps)
                {
                    return (false, DboStrings.Get(DboStrings.Keys.SwfExporterDownloadUrlInvalid), null);
                }
                if (response.Content.Headers.ContentLength is long declared
                    && declared > MaxExporterDownloadBytes)
                {
                    return (false,
                        "SWF animation exporter package exceeds the "
                        + (MaxExporterDownloadBytes / 1024 / 1024) + " MB download limit.",
                        null);
                }
                await using var src = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                await using var dst = File.Create(tmpZip);
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, cancellationToken)
                           .ConfigureAwait(false)) > 0)
                {
                    downloaded += read;
                    if (downloaded > MaxExporterDownloadBytes)
                    {
                        return (false,
                            "SWF animation exporter package exceeds the "
                            + (MaxExporterDownloadBytes / 1024 / 1024) + " MB download limit.",
                            null);
                    }
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await using (var fs = File.OpenRead(tmpZip))
            {
                byte[] hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
                string actual = Convert.ToHexString(hash);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, DboStrings.Get(DboStrings.Keys.SwfExporterHashMismatch), null);
                }
            }

            progress?.Report(DboStrings.Get(DboStrings.Keys.SwfExporterExtracting));
            // 先解壓到同層 staging，不直接覆蓋既有目錄；驗證含 exe 才替換。
            stagingDir = ExporterDirectory.TrimEnd(Path.DirectorySeparatorChar,
                             Path.AltDirectorySeparatorChar)
                         + ".staging-" + Guid.NewGuid().ToString("N");
            ExtractZipSafely(tmpZip, stagingDir);
            string? stagedExe = ExporterExeNames
                .Select(name => Path.Combine(stagingDir, name))
                .FirstOrDefault(File.Exists);
            if (stagedExe == null)
            {
                return (false, DboStrings.Get(DboStrings.Keys.SwfExporterExeNotInPackage), null);
            }

            // 原子替換：舊目錄先改名備份，staging 改名就位，成功才刪備份；
            // 任一步失敗回復備份，舊版 exporter 保持可用。
            if (Directory.Exists(ExporterDirectory))
            {
                backupDir = ExporterDirectory.TrimEnd(Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar)
                            + ".old-" + Guid.NewGuid().ToString("N");
                Directory.Move(ExporterDirectory, backupDir);
            }
            try
            {
                Directory.Move(stagingDir, ExporterDirectory);
                stagingDir = null;
            }
            catch
            {
                if (backupDir != null && Directory.Exists(backupDir)
                    && !Directory.Exists(ExporterDirectory))
                {
                    Directory.Move(backupDir, ExporterDirectory);
                    backupDir = null;
                }
                throw;
            }
            if (backupDir != null)
            {
                try { Directory.Delete(backupDir, recursive: true); } catch { }
                backupDir = null;
            }

            string? exe = ResolveExporterPath(null);
            if (exe == null)
            {
                return (false, DboStrings.Get(DboStrings.Keys.SwfExporterExeNotInPackage), null);
            }
            return (true, DboStrings.Format(DboStrings.Keys.SwfExporterReady, Path.GetFileName(exe)), exe);
        }
        catch (OperationCanceledException)
        {
            return (false, DboStrings.Get(DboStrings.Keys.SwfAnimationCancelled), null);
        }
        catch (Exception ex)
        {
            return (false, DboStrings.Format(DboStrings.Keys.SwfExporterDownloadFailed, ex.Message), null);
        }
        finally
        {
            if (tmpZip != null)
            {
                try { File.Delete(tmpZip); } catch { }
            }
            if (stagingDir != null && Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
            // 替換成功後 backup 已刪；若 backup 還在表示回復也失敗，
            // 留著備份目錄供手動救援，不刪。
        }
    }


    private static bool IsSha256Hex(string text)
        => text.Length == 64 && text.All(c =>
            c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');


    /// <summary>
    /// 解壓 exporter 包到 staging（stage12 zip bomb 防護）：
    /// 檔案數 ≤2000、解壓總量 ≤512 MiB（宣告長度先擋、串流複製再計數，
    /// 不信任 zip header 自報大小）、防 zip-slip。超限擲 InvalidDataException，
    /// 呼叫端清掉 staging、保留舊版目錄。
    /// </summary>
    private static void ExtractZipSafely(string zipPath, string destDir)
    {
        string root = Path.GetFullPath(destDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(destDir);
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxExporterEntries)
        {
            throw new InvalidDataException(
                "exporter package has too many files (limit " + MaxExporterEntries + ")");
        }
        long declaredTotal = 0;
        foreach (var entry in archive.Entries)
        {
            declaredTotal += entry.Length;
            if (declaredTotal > MaxExporterExtractedBytes)
            {
                throw new InvalidDataException(
                    "exporter package extracted size exceeds limit "
                    + MaxExporterExtractedBytes + " bytes");
            }
        }
        long extractedTotal = 0;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal)
                || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
            {
                continue;
            }
            string dest = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("zip entry escapes destination: " + entry.FullName);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var src = entry.Open();
            using var dst = new FileStream(dest, FileMode.Create,
                FileAccess.Write, FileShare.None, bufferSize: 81920);
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                extractedTotal += read;
                if (extractedTotal > MaxExporterExtractedBytes)
                {
                    throw new InvalidDataException(
                        "exporter package extracted size exceeds limit "
                        + MaxExporterExtractedBytes + " bytes");
                }
                dst.Write(buffer, 0, read);
            }
        }
    }


    /// <summary>
    /// 把 SWF 轉成幀序列（png）並快取。快取鍵 = SWF SHA256 + 幀數 + 寬度。
    /// exporter 不存在 → 誠實降級訊息（不假裝能播）；子程序隔離 + 逾時 + 可取消。
    ///
    /// ⚠ 未實機確認：exporter CLI 參數只用了規劃研究查證過的 --frames/--width/--force-play，
    /// 輸出位置假設「寫到目前工作目錄」（故工作目錄設為隔離暫存目錄，轉完收集 *.png）。
    /// 「關 script access / 禁外部 URL」參數查不到，不編造；整合時須在 Windows 上
    /// 跑 exporter --help 核對後再調整（見 INTEGRATION.md）。
    /// </summary>
    public async Task<SwfAnimationResult> ExportAnimationAsync(
        string? swfPath, SwfAnimationOptions options,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        string path = (swfPath ?? "").Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            return SwfAnimationResult.Fail(DboStrings.Get(DboStrings.Keys.SwfFileNotFound));
        }

        byte[] raw;
        SwfDocument header;
        try
        {
            // stage12（審查 16）：先查大小、串流計數，>64MB 不整檔讀入。
            cancellationToken.ThrowIfCancellationRequested();
            raw = ReadSwfFileCapped(path);
            header = ParseSwfHeaderOnly(raw);
        }
        catch (SwfParseException ex)
        {
            return SwfAnimationResult.Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return SwfAnimationResult.Fail(DboStrings.Get(DboStrings.Keys.SwfAnimationCancelled));
        }
        catch (Exception ex)
        {
            return SwfAnimationResult.Fail(DboStrings.Format(DboStrings.Keys.SwfAnimationFailed, ex.Message));
        }

        int maxFrames = Math.Clamp(options.MaxFrames, 1, 3600);
        int frames = Math.Clamp(header.FrameCount, 1, maxFrames);
        int maxWidth = Math.Clamp(options.MaxWidth, 320, 3840);
        int width = header.StageWidth > 0 ? Math.Min(header.StageWidth, maxWidth) : maxWidth;
        int height = header.StageWidth > 0 && header.StageHeight > 0
            ? Math.Max(1, (int)Math.Round((double)header.StageHeight * width / header.StageWidth))
            : 0;
        double fps = header.FrameRate > 0 ? header.FrameRate : 24;

        string hash = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        string cacheDir = Path.Combine(FrameCacheDirectory, $"{hash[..16]}_{frames}f_{width}w");

        // 快取命中：目錄在且有幀檔就直接回，不重跑 exporter（exporter 被刪了也能播舊幀）。
        var cached = ListFrameFiles(cacheDir);
        if (cached.Count > 0)
        {
            return new SwfAnimationResult
            {
                Success = true,
                Message = DboStrings.Format(DboStrings.Keys.SwfAnimationFromCache, cached.Count),
                FrameDirectory = cacheDir,
                FrameFiles = cached,
                Fps = fps,
                Width = width,
                Height = height,
                FromCache = true,
            };
        }

        string? exporter = ResolveExporterPath(options.ExporterPath);
        if (exporter == null)
        {
            return SwfAnimationResult.Fail(DboStrings.Get(
                string.IsNullOrWhiteSpace(options.ExporterPath)
                    ? DboStrings.Keys.SwfExporterNotInstalled
                    : DboStrings.Keys.SwfExporterPathInvalid));
        }

        string workDir = Path.Combine(Path.GetTempPath(), "dbozero_swf_export_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(workDir);
            // SWF 複製進隔離目錄：相對路徑載入只能碰到這個目錄，碰不到使用者其他檔案。
            string isolatedSwf = Path.Combine(workDir, "input.swf");
            await File.WriteAllBytesAsync(isolatedSwf, raw, cancellationToken).ConfigureAwait(false);

            progress?.Report(DboStrings.Format(DboStrings.Keys.SwfAnimationExporting, frames));

            var startInfo = new ProcessStartInfo
            {
                FileName = exporter,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // 保守參數（規劃查證過的）：幀數上限、寬度上限、強制播放時間軸。
            // 未確認的參數（script access / 外部 URL / 輸出路徑）不編造，見上方註解。
            startInfo.ArgumentList.Add("--frames");
            startInfo.ArgumentList.Add(frames.ToString());
            startInfo.ArgumentList.Add("--width");
            startInfo.ArgumentList.Add(width.ToString());
            startInfo.ArgumentList.Add("--force-play");
            startInfo.ArgumentList.Add(isolatedSwf);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return SwfAnimationResult.Fail(DboStrings.Get(DboStrings.Keys.SwfExporterStartFailed));
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            int timeoutSeconds = Math.Clamp(options.TimeoutSeconds, 10, 1800);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return SwfAnimationResult.Fail(DboStrings.Get(
                    cancellationToken.IsCancellationRequested
                        ? DboStrings.Keys.SwfAnimationCancelled
                        : DboStrings.Keys.SwfAnimationTimeout));
            }

            string stderr = "";
            try { stderr = await stderrTask.ConfigureAwait(false); } catch { }
            try { _ = await stdoutTask.ConfigureAwait(false); } catch { }

            var produced = ListFrameFiles(workDir);
            if (process.ExitCode != 0 || produced.Count == 0)
            {
                string tail = TailLines(stderr, 3);
                return SwfAnimationResult.Fail(DboStrings.Format(
                    DboStrings.Keys.SwfExporterNoFrames, process.ExitCode, tail));
            }
            if (produced.Count > maxFrames)
            {
                produced = produced.Take(maxFrames).ToList();
            }

            // 搬進快取目錄（同磁碟 rename，跨磁碟退回複製）。
            Directory.CreateDirectory(FrameCacheDirectory);
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
            Directory.CreateDirectory(cacheDir);
            var finalFrames = new List<string>();
            for (int i = 0; i < produced.Count; i++)
            {
                string dest = Path.Combine(cacheDir, $"frame_{i:D5}.png");
                File.Move(produced[i], dest, overwrite: true);
                finalFrames.Add(dest);
            }
            var manifest = new
            {
                sourceSwf = Path.GetFileName(path),
                sha256 = hash,
                frames = finalFrames.Count,
                fps,
                width,
                height,
                exportedAtUtc = DateTime.UtcNow.ToString("o"),
            };
            await File.WriteAllTextAsync(
                Path.Combine(cacheDir, "manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken).ConfigureAwait(false);

            string message = DboStrings.Format(DboStrings.Keys.SwfAnimationExported, finalFrames.Count);
            if (header.FrameCount > maxFrames)
            {
                message += " " + DboStrings.Format(DboStrings.Keys.SwfAnimationTruncated,
                    header.FrameCount, maxFrames);
            }
            if (header.FrameCount <= 1)
            {
                message += " " + DboStrings.Get(DboStrings.Keys.SwfAnimationSingleFrame);
            }

            return new SwfAnimationResult
            {
                Success = true,
                Message = message,
                FrameDirectory = cacheDir,
                FrameFiles = finalFrames,
                Fps = fps,
                Width = width,
                Height = height,
                FromCache = false,
            };
        }
        catch (OperationCanceledException)
        {
            return SwfAnimationResult.Fail(DboStrings.Get(DboStrings.Keys.SwfAnimationCancelled));
        }
        catch (Exception ex)
        {
            return SwfAnimationResult.Fail(DboStrings.Format(DboStrings.Keys.SwfAnimationFailed, ex.Message));
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }


    /// <summary>列目錄內幀檔（*.png，依檔名排序）；目錄不存在回空清單。</summary>
    private static List<string> ListFrameFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return new List<string>();
            }
            return Directory.GetFiles(dir, "*.png")
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }


    private static string TailLines(string text, int lines)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        var parts = text.Trim().Split('\n');
        return string.Join(" ", parts.Skip(Math.Max(0, parts.Length - lines))).Trim();
    }
}
