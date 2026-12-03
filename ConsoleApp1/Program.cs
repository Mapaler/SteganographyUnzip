using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;      // ArchiveFactory（随机访问兜底）
using SharpCompress.Common;         // ReaderOptions / ExtractionOptions
using SharpCompress.Readers;        // ReaderFactory / IReader

namespace SteganographyUnzipTest
{
    /// <summary>
    /// 隐写压缩包零拷贝提取器（SharpCompress 0.50.x）
    ///
    /// 已核对 master 分支 docs/API.md 的 API 事实：
    ///   ReaderFactory  只有 OpenReader(Stream, ReaderOptions?) 与 OpenAsyncReader(...)，没有 Open
    ///   ArchiveFactory 只有 OpenArchive(Stream, ReaderOptions?) 等，没有 Open
    ///   OpenReader 返回 IReader（同步），其写盘扩展方法是【同步】的 WriteEntryToDirectory；
    ///   带 Async 的 WriteEntryToDirectoryAsync 属于 IAsyncReader，需改用 OpenAsyncReader 才有。
    ///   本版走同步写盘路径（HDD 顺序读 + 零拷贝，同步写盘无劣势）。
    ///   Factory 的 Stream 重载默认 LeaveStreamOpen = true
    /// </summary>
    internal static class Program
    {
        // 压缩包特征码
        private static readonly byte[] ZipSig = { 0x50, 0x4B, 0x03, 0x04 };                       // PK 03 04
        private static readonly byte[] SzSig = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };           // 7z
        private static readonly byte[] RarSig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };     // Rar! 1A 07 00
        private static readonly byte[] Rar5Sig = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 }; // RAR5

        private static async Task Main(string[] args)
        {
            string filePath = args.Length > 0 ? args[0] : "test.mp4";
            string? password = args.Length > 1 ? args[1] : null;
            string outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Output");

            if (!File.Exists(filePath))
            {
                Console.WriteLine("[错误] 找不到文件: " + filePath);
                return;
            }

            Console.WriteLine("=== 分析: " + Path.GetFileName(filePath) + " (" +
                              (new FileInfo(filePath).Length / 1024.0 / 1024.0).ToString("F1") + " MB) ===");

            try
            {
                await ProcessAsync(filePath, outputDir, password).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[异常] " + ex.GetType().Name + ": " + ex.Message);
            }

            Console.WriteLine();
            Console.WriteLine("按任意键退出...");
            try { Console.ReadKey(); } catch { /* 重定向输出时无控制台，忽略 */ }
        }

        private static async Task ProcessAsync(string filePath, string outputDir, string? password)
        {
            // 需要 Seek（ZIP 读中央目录 / 7z 读尾部头），所以用 RandomAccess 而不是 SequentialScan
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                                          FileShare.Read, bufferSize: 1 << 20, FileOptions.RandomAccess);

            // 1) 读文件头，判断是否标准压缩包
            byte[] header = new byte[8];
            await ReadExactlyAsync(fs, header).ConfigureAwait(false);
            fs.Position = 0;

            if (IsPureArchive(header))
            {
                Console.WriteLine("[检测] 标准压缩包，直接流式解压...");
                await ExtractAsync(fs, outputDir, password, offset: -1).ConfigureAwait(false);
                return;
            }

            // 2) 隐写：扫描特征码定位偏移
            Console.WriteLine("[检测] 非标准包头，扫描隐写偏移...");
            fs.Position = 0;
            long offset = await FindArchiveOffsetAsync(fs).ConfigureAwait(false);

            if (offset < 0)
            {
                Console.WriteLine("[结果] 未找到任何压缩包特征码");
                return;
            }

            Console.WriteLine("[发现] 压缩包起始偏移: " + offset + " 字节");
            Console.WriteLine("[解压] 零拷贝模式（不生成中间 zip）...");

            // 3) 偏移视图流直接喂给 Reader —— 不落中间文件
            await ExtractAsync(fs, outputDir, password, offset).ConfigureAwait(false);
        }

        private static bool IsPureArchive(byte[] header) =>
            header.StartsWith(ZipSig) || header.StartsWith(SzSig) ||
            header.StartsWith(RarSig) || header.StartsWith(Rar5Sig);

        /// <summary>
        /// 统一解压入口。offset 小于 0 从头读，否则从偏移处读。全程不写中间文件。
        /// 主路径 ReaderFactory.OpenReader（顺序流式，机械硬盘友好）；
        /// 失败再退 ArchiveFactory.OpenArchive（随机访问，适合 7z / 加密头 RAR）。
        /// </summary>
        private static async Task ExtractAsync(FileStream fs, string outputDir, string? password, long offset)
        {
            Directory.CreateDirectory(outputDir);

            var readerOptions = new ReaderOptions
            {
                Password = password,
                LeaveStreamOpen = true,                                   // 别让它关掉我们的流
                ArchiveEncoding = new ArchiveEncoding { Default = Encoding.UTF8 }
            };

            var extractOptions = new ExtractionOptions
            {
                ExtractFullPath = true,
                Overwrite = true
            };

            // 用局部变量持有，交给外层 using 统一释放
            Stream source = offset < 0 ? fs : new OffsetReadStream(fs, offset);

            using (source)
            {
                try
                {
                    // OpenReader 返回 IReader（同步接口）
                    using var reader = ReaderFactory.OpenReader(source, readerOptions);

                    int count = 0;
                    while (reader.MoveToNextEntry())
                    {
                        if (reader.Entry.IsDirectory) continue;

                        // 关键修复：IReader 的写盘方法是【同步】的 WriteEntryToDirectory
                        //（带 Async 的 WriteEntryToDirectoryAsync 属于 IAsyncReader，需 OpenAsyncReader 才有）
                        reader.WriteEntryToDirectory(outputDir, extractOptions);

                        count++;
                        Console.WriteLine("  -> " + reader.Entry.Key);
                    }
                    Console.WriteLine("[完成] Reader 模式共解压 " + count + " 个文件到 " + outputDir);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.WriteLine("[提示] Reader 模式失败: " + ex.Message);
                    Console.WriteLine("[切换] Archive 模式（随机访问）重试...");
                }

                // 兜底：7z / 加密头 RAR 等需要先随机读头的格式
                if (!source.CanSeek)
                {
                    Console.WriteLine("[失败] 当前流不支持 Seek，Archive 模式也不可用");
                    return;
                }

                using var archive = ArchiveFactory.OpenArchive(source, readerOptions);
                archive.WriteToDirectory(outputDir, extractOptions);
                Console.WriteLine("[完成] Archive 模式解压到 " + outputDir);
            }
        }

        /// <summary>
        /// 终极严谨版滑动窗口扫描：解决跨块截断且偏移量绝对精准
        /// </summary>
        static async Task<long> FindArchiveOffsetAsync(FileStream fs)
        {
            fs.Position = 0;

            const int ChunkSize = 1024 * 1024; // 每次读 1MB
            byte[] buffer = new byte[ChunkSize];

            long absoluteOffset = 0; // 当前 buffer[0] 对应的真实文件物理偏移
            int overlap = 8;         // 预留 8 字节防止特征码跨块被切断
            int carry = 0;           // 上一块末尾保留下来的字节数

            while (true)
            {
                // 1. 从 carry 的位置开始读，把 buffer 填满
                int read = await fs.ReadAsync(buffer.AsMemory(carry, ChunkSize - carry));
                if (read == 0) break; // 文件读完

                int totalBytes = carry + read; // 当前 buffer 里实际有效的数据总长度
                ReadOnlySpan<byte> span = buffer.AsSpan(0, totalBytes);

                // 2. 在当前块中查找特征码
                int idx = span.IndexOf(ZipSig);
                if (idx >= 0)
                {
                    // 找到后，需要判断特征码是在“重叠区”还是“新数据区”
                    if (idx < carry)
                    {
                        // 情况 A: 特征码在重叠区（即上一块末尾）
                        // 这意味着它在上一轮就应该被找到，但因为我们只查新数据，所以漏了。
                        // 它的真实偏移 = 上一块的起始偏移 + (carry - overlap + idx)
                        // 但更简单的理解是：它就是当前 absoluteOffset 之前的某个位置。
                        // 实际上，如果 idx < carry，说明它在上一轮的 overlap 区域。
                        // 上一轮的 absoluteOffset 是 (absoluteOffset - (read - (carry - overlap)))
                        // 这个逻辑太复杂，我们换一种更清晰的方式。

                        // 更清晰的理解：
                        // 当前 absoluteOffset 指向的是 buffer[carry] 的位置。
                        // 所以 buffer[idx] 的真实偏移 = absoluteOffset - carry + idx;
                        return absoluteOffset - carry + idx;
                    }
                    else
                    {
                        // 情况 B: 特征码在新数据区
                        // 它的真实偏移 = 当前块的物理起点 + (idx - carry)
                        // 但注意，absoluteOffset 已经指向了 buffer[carry] 的位置
                        // 所以直接 absoluteOffset + (idx - carry) 即可
                        return absoluteOffset + (idx - carry);
                    }
                }

                // 3. 没找到，准备滑动到下一块
                // 把当前块末尾的 overlap 个字节，挪到下一次读取的开头
                carry = Math.Min(overlap, totalBytes);
                if (carry > 0)
                {
                    buffer.AsSpan(totalBytes - carry, carry).CopyTo(buffer.AsSpan(0));
                }

                // 4. 更新下一块的物理起点
                // 下一块的起点 = 当前块的起点 + 本次新读取的字节数
                absoluteOffset += read;
            }
            return -1;
        }

        private static async Task ReadExactlyAsync(Stream s, Memory<byte> buf)
        {
            int total = 0;
            while (total < buf.Length)
            {
                int n = await s.ReadAsync(buf[total..]).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("文件过短");
                total += n;
            }
        }
    }

    /// <summary>
    /// 零拷贝偏移视图流：把 [offset, end) 伪装成独立流，不复制任何数据。
    /// 抽象成员全部显式实现。注意参数类型易错点：
    ///   Write 的 Span 版参数是 ReadOnlySpan<byte>
    ///   WriteAsync 的是 ReadOnlyMemory<byte>（不是 Memory）
    /// </summary>
    public sealed class OffsetReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _offset;
        private long _position;

        public OffsetReadStream(Stream inner, long offset)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (!inner.CanSeek) throw new ArgumentException("内部流必须支持 Seek", nameof(inner));
            _offset = offset;
            _position = 0;
            _inner.Position = offset;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Math.Max(0, _inner.Length - _offset);

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
                _inner.Position = _offset + _position;
            }
        }

        public override void Flush() { }

        // ---- 同步读 ----
        public override int Read(byte[] buffer, int offset, int count)
        {
            _inner.Position = _offset + _position;
            int n = _inner.Read(buffer, offset, count);
            _position += n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            _inner.Position = _offset + _position;
            int n = _inner.Read(buffer);
            _position += n;
            return n;
        }

        // ---- 异步读 ----
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            _inner.Position = _offset + _position;
            int n = await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            _position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        // ---- Seek ----
        public override long Seek(long offset, SeekOrigin origin)
        {
            long newPos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (newPos < 0) throw new IOException("Seek 到负位置");
            _position = newPos;
            _inner.Position = _offset + _position;
            return _position;
        }

        // ---- 只读流：写操作一律抛异常 ----
        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("只读流");

        public override void Write(ReadOnlySpan<byte> buffer)
            => throw new NotSupportedException("只读流");

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
            => throw new NotSupportedException("只读流");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => throw new NotSupportedException("只读流");

        public override void SetLength(long value)
            => throw new NotSupportedException("只读流");
    }
}
