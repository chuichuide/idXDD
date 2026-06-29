using System.Runtime.InteropServices;
using System.Text;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

// --- 進入點與 CLI 解析 ---
if (args.Length == 0)
{
    Console.WriteLine("使用方式: idXDD <path_to_idx_1> [path_to_idx_2] ...");
    Console.WriteLine("也可以直接將多個 .idx 檔案直接拖曳到程式的圖示上");
    Console.WriteLine("垂垂 發佈於 巴哈姆特/蘑菇物語 論壇");
    Console.WriteLine("https://forum.gamer.com.tw/B.php?bsn=9835");
    Console.WriteLine("https://moguwuyu.com/");
    Console.WriteLine("https://github.com/chuichuide/idXDD");
    Console.ReadLine(); // 保留視窗
    return;
}

Console.WriteLine($"準備處理 {args.Length} 個項目...\n");

foreach (string arg in args)
{
    if (!File.Exists(arg))
    {
        Console.WriteLine($"[WARNING] 找不到檔案，已略過: {arg}");
        continue;
    }

    if (!arg.EndsWith(".idx", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine($"[WARNING] 不是 .idx 檔案，已略過: {arg}");
        continue;
    }

    ProcessArchive(arg);
    Console.WriteLine(new string('-', 50));
}

Console.WriteLine("\n所有任務已完成！請按任意鍵結束...");
Console.ReadKey(); // 拖曳執行完畢後保留視窗，方便查看結果

// ====================================================================================
// 主要提取邏輯 (封裝成方法以支援多檔案迴圈呼叫)
// ====================================================================================

static void ProcessArchive(string idxPath)
{
    string iddPath = Path.ChangeExtension(idxPath, ".idd");

    // 將輸出目錄設定在 idx 檔案所在目錄下，方便拖曳使用
    string baseDir = Path.GetDirectoryName(idxPath) ?? ".";
    string outDir = Path.Combine(baseDir, "extracted", Path.GetFileNameWithoutExtension(idxPath));

    Console.WriteLine($"[*] 正在處理: {Path.GetFileName(idxPath)}");

    if (!File.Exists(iddPath))
    {
        Console.WriteLine($"    [ERROR] 找不到對應的 IDD 檔案: {iddPath}");
        return;
    }

    Directory.CreateDirectory(outDir);

    // --- 1. 讀取並解密 IDX (Zero-Copy Span 處理) ---
    byte[] idxBytes = File.ReadAllBytes(idxPath);
    Span<byte> idxSpan = idxBytes;

    if (idxSpan.Length < 4)
    {
        Console.WriteLine($"    [ERROR] 檔案過小，無法讀取 Key。");
        return;
    }

    uint fileKeyOrCount = MemoryMarshal.Read<uint>(idxSpan); // 取得前 4 bytes 作為 Key

    if (fileKeyOrCount > 0x1000000) // 辨別舊版格式用的 舊版沒加密 前 4 bytes 是數量
    {
        DecryptIdx(idxSpan, fileKeyOrCount);
    }

    // --- 2. 解析 IDX 標頭與 Entry ---
    List<IdxEntry> entries;
    try
    {
        entries = ParseIdx(idxSpan);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"    [ERROR] 解析索引失敗: {ex.Message}");
        return;
    }

    Console.WriteLine($"    找到 {entries.Count} 個資源。開始提取至 '{outDir}'...");

    // --- 3. 併發提取資源 (利用 RandomAccess 達到高吞吐量 I/O) ---
    using Microsoft.Win32.SafeHandles.SafeFileHandle iddHandle =
        File.OpenHandle(iddPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
    long iddSize = RandomAccess.GetLength(iddHandle);

    int extracted = 0, errors = 0;

    Parallel.ForEach(entries, entry =>
    {
        if (entry.Offset + entry.Length > iddSize)
        {
            Console.WriteLine($"    [ERROR] 超出邊界: {entry.Name}");
            Interlocked.Increment(ref errors);
            return;
        }

        try
        {
            // 直接從硬碟特定 Offset 讀取資料到 Buffer
            byte[] buffer = new byte[entry.Length];
            RandomAccess.Read(iddHandle, buffer, entry.Offset);

            if (entry.EntryKey != 0)
            {
                DecryptData(buffer, entry.EntryKey);
            }

            string ext = DetectExtension(buffer);
            string safeName = GetSafePath(entry.Name);
//            string safeName = entry.Name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string outPath = Path.Combine(outDir, safeName + ext);

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, buffer);
            Interlocked.Increment(ref extracted);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    [ERROR] {entry.Name}: {ex.Message}");
            Interlocked.Increment(ref errors);
        }
    });

    Console.WriteLine($"    完成！成功: {extracted}, 錯誤: {errors}");
}

static string GetSafePath(string entryName)
{
    ArgumentNullException.ThrowIfNull(entryName);

    // 1. 取得非法字元集合（注意：此處它是 char[]，可以直接當作物件傳遞）
    char[] invalidChars = Path.GetInvalidFileNameChars();

    // 2. 將 entryName 與 invalidChars 封裝成一個元組傳入，避免 Lambda 擷取變數
    return string.Create(entryName.Length, (entryName, invalidChars), (span, state) =>
    {
        var (name, badChars) = state;

        // 在 Lambda 內部將 char[] 轉為 Span，效率極高且安全
        ReadOnlySpan<char> invalidSpan = badChars;

        for (int i = 0; i < name.Length; i++)
        {
            span[i] = name[i] switch
            {
                '/' or '\\' => Path.DirectorySeparatorChar,

                // 使用在內部轉換出來的 Span 進行比對
                var c when invalidSpan.Contains(c) => '_',

                var c => c
            };
        }
    });
}

// ====================================================================================
// 內部方法與高效能解密邏輯
// ====================================================================================

static void DecryptIdx(Span<byte> raw, uint key)
{
    if (raw.Length < 4) return;

    Span<uint> dwords = MemoryMarshal.Cast<byte, uint>(raw);
    uint prevDec = dwords[0] ^ key;
    dwords[0] = prevDec;

    for (int i = 1; i < dwords.Length; i++)
    {
        uint dec = dwords[i] ^ prevDec;
        dwords[i] = dec;
        prevDec = dec;
    }

    int rem = raw.Length % 4;
    if (rem > 0)
    {
        Span<byte> tail = raw[^rem..];
        Span<byte> keyBytes = BitConverter.GetBytes(prevDec);
        for (int i = 0; i < rem; i++)
        {
            tail[i] ^= keyBytes[i];
        }
    }
}

static void DecryptData(Span<byte> data, uint key)
{
    Span<uint> dwords = MemoryMarshal.Cast<byte, uint>(data);
    for (int i = 0; i < dwords.Length; i++)
    {
        dwords[i] ^= key;
    }

    int rem = data.Length % 4;
    if (rem > 0)
    {
        Span<byte> tail = data[^rem..];
        Span<byte> keyBytes = BitConverter.GetBytes(key);
        for (int i = 0; i < rem; i++)
        {
            tail[i] ^= keyBytes[i];
        }
    }
}

static List<IdxEntry> ParseIdx(ReadOnlySpan<byte> dec)
{
    uint d0 = MemoryMarshal.Read<uint>(dec);
    uint d1 = MemoryMarshal.Read<uint>(dec[4..]);
    uint d2 = MemoryMarshal.Read<uint>(dec[8..]);

    uint entryCount;
    int offset;
    bool hasEntryKey;

    if (d0 == 0)
    { // 新版格式
        if (d1 != 15) throw new InvalidDataException("Unknown extended IDX format.");
        entryCount = d2;
        offset = 12;
        hasEntryKey = true;
    }
    else
    { // 舊版格式
        entryCount = d0;
        offset = 4;
        hasEntryKey = false;
    }

    var entries = new List<IdxEntry>((int)entryCount);

    for (int i = 0; i < entryCount; i++)
    {
        uint nameLen = MemoryMarshal.Read<uint>(dec[offset..]);
        offset += 4;

        string name = Encoding.GetEncoding(949).GetString(dec.Slice(offset, (int)nameLen)).TrimEnd('\0'); // 最早的客戶端裡有用韓文當名字的
//        string name = Encoding.ASCII.GetString(dec.Slice(offset, (int)nameLen)).TrimEnd('\0');
        offset += (int)nameLen;

        uint iddOff = MemoryMarshal.Read<uint>(dec[offset..]);
        uint length = MemoryMarshal.Read<uint>(dec[(offset + 4)..]);
        offset += 8;

        uint crc = 0;
        uint entryKey = 0;
        if (hasEntryKey)
        {
            crc = MemoryMarshal.Read<uint>(dec[offset..]);
            entryKey = MemoryMarshal.Read<uint>(dec[(offset + 4)..]);
            offset += 8;
        }
        /*        uint iddOff = MemoryMarshal.Read<uint>(dec[offset..]);
                uint length = MemoryMarshal.Read<uint>(dec[(offset + 4)..]);
                uint crc = MemoryMarshal.Read<uint>(dec[(offset + 8)..]);
                offset += 12;

                uint entryKey = 0;
                if (hasEntryKey)
                {
                    entryKey = MemoryMarshal.Read<uint>(dec[offset..]);
                    offset += 4;
                }*/

        entries.Add(new IdxEntry(name, iddOff, length, crc, entryKey));
    }

    return entries;
}

static string DetectExtension(ReadOnlySpan<byte> data)
{
    if (data.Length < 4) return ".bin";

    if (data.StartsWith("BM"u8)) return ".bmp";

    if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8])) return ".jpg";
    if (data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G'])) return ".png";
    if (data.StartsWith("GIF8"u8)) return ".gif";
    if (data.StartsWith("OggS"u8)) return ".ogg";
    if (data.StartsWith("ID3"u8) ||
        data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFB]) ||
        data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xF3]) ||
        data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xF2])) return ".mp3";
    if (data.StartsWith("<?xml"u8)) return ".xml";
    if (data.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04])) return ".zip";
    if (data.StartsWith("MZ"u8)) return ".exe";

    if (data.StartsWith("RIFF"u8) && data.Length >= 12)
    {
        var sub = data.Slice(8, 4);
        if (sub.SequenceEqual("WAVE"u8)) return ".wav";
        if (sub.SequenceEqual("AVI "u8)) return ".avi";
        return ".riff";
    }

    // 文字檔啟發式檢測 (檢查前 128 bytes)
    int sampleLen = Math.Min(128, data.Length);
    bool isText = true;
    for (int i = 0; i < sampleLen; i++)
    {
        byte b = data[i];
        if (b != 0 && (b < 0x09 || (b > 0x0D && b < 0x20) || b >= 0x80))
        {
            isText = false;
            break;
        }
    }

    if (isText) return ".txt";

    // 專有二進位格式
    return ".i16";
}

// C# 12/14 簡潔的唯讀結構體 (Primary Constructor)
readonly record struct IdxEntry(string Name, uint Offset, uint Length, uint Crc, uint EntryKey);