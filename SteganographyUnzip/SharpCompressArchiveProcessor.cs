using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace SteganographyUnzip;

public sealed class ArchiveProcessor
{
    private static readonly (string Format, byte[] Signature, int Priority)[] SteganographySignatures =
    {
        // ZIP local file header: PK\x03\x04
        ("ZIP", new byte[] { 0x50, 0x4B, 0x03, 0x04 }, 0),
        // ZIP end of central directory (empty ZIP archives): PK\x05\x06
        ("ZIP", new byte[] { 0x50, 0x4B, 0x05, 0x06 }, 0),
        // ZIP spanning marker: PK\x07\x08
        ("ZIP", new byte[] { 0x50, 0x4B, 0x07, 0x08 }, 0),
        // 7z signature: 7z\xBC\xAF\x27\x1C
        ("7z", new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }, 1),
        // RAR 4.x signature: Rar!\x1A\x07\x00
        ("RAR", new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }, 2),
        // RAR 5.x signature: Rar!\x1A\x07\x01\x00
        ("RAR", new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 }, 2)
    };

    private static readonly Regex PartVolumePattern = new(@"\.part(?<number>\d+)\.(?:rar|zip|7z)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VolVolumePattern = new(@"\.vol(?<number>\d+)\.(?:rar|zip|7z)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NumberedVolumePattern = new(@"\.(?:zip|7z|rar)\.(?<number>\d{3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SideVolumePattern = new(@"\.(?:z\d{2}|r\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly DirectoryInfo _outputDir;
    private readonly DirectoryInfo _tempDir;
    private readonly string? _userProvidedPassword;
    private readonly List<string>? _additionalPasswords;
    private readonly string? _clipboardPassword;
    private readonly int _maxNestingLevel;
    private readonly bool _deleteOriginalFile;

    public ArchiveProcessor(
        string outputDirectory,
        string tempDirectory,
        string? userProvidedPassword,
        List<string>? additionalPasswords,
        string? clipboardPassword,
        int maxNestingLevel,
        bool deleteOriginalFile)
    {
        if (maxNestingLevel < 1)
            throw new ArgumentOutOfRangeException(nameof(maxNestingLevel), "最大嵌套层数必须大于 0。");

        _outputDir = new DirectoryInfo(outputDirectory);
        _tempDir = new DirectoryInfo(tempDirectory);
        _userProvidedPassword = userProvidedPassword;
        _additionalPasswords = additionalPasswords;
        _clipboardPassword = clipboardPassword;
        _maxNestingLevel = maxNestingLevel;
        _deleteOriginalFile = deleteOriginalFile;
    }

    public async Task ProcessAsync(string inputPath, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_outputDir.FullName);
        Directory.CreateDirectory(_tempDir.FullName);

        var inputFile = new FileInfo(inputPath);
        if (!inputFile.Exists)
            throw new FileNotFoundException($"输入文件不存在: {inputPath}");

        bool archiveExtracted = await ProcessFileAsync(inputFile, inheritedPassword: null, depth: 1, isOriginal: true, cancellationToken);
        if (_deleteOriginalFile && archiveExtracted)
            DeleteOriginalFiles(inputFile);

        Console.WriteLine("\n🎉 文件处理完成！");
    }

    private async Task<bool> ProcessFileAsync(
        FileInfo currentFile,
        string? inheritedPassword,
        int depth,
        bool isOriginal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!currentFile.Exists)
            throw new FileNotFoundException($"待处理文件不存在: {currentFile.FullName}");

        Console.WriteLine($"\n📦 探测: {currentFile.Name} ({currentFile.Length / 1024 / 1024} MiB)");
        var extractionDir = new DirectoryInfo(Path.Combine(_tempDir.FullName, Path.GetRandomFileName()));
        extractionDir.Create();
#if DEBUG
        bool completed = false;
#endif

        try
        {
            var passwordProvider = new PasswordCandidateProvider();
            List<string> passwords = passwordProvider.GetCandidatePasswords(
                _userProvidedPassword,
                currentFile.FullName,
                inheritedPassword,
                _additionalPasswords,
                _clipboardPassword);

            string? effectivePassword = TryExtract(currentFile, extractionDir, passwords, cancellationToken);
            if (effectivePassword == null)
            {
                if (isOriginal)
                    Console.WriteLine($"📄 未检测到压缩包特征，保留原始文件不变: {currentFile.Name}");
                else
                {
                    Console.WriteLine($"📄 未检测到嵌套压缩包，作为最终文件保存: {currentFile.Name}");
                    MoveFileToOutput(currentFile, _outputDir);
                }

#if DEBUG
                completed = true;
#endif
                return false;
            }

            List<FileInfo> extractedFiles = extractionDir.GetFiles("*", SearchOption.AllDirectories).ToList();
            bool continueUnpacking = extractedFiles.Count == 1 || IsVolumeSet(extractedFiles);

            if (continueUnpacking)
            {
                if (depth >= _maxNestingLevel)
                    throw new InvalidOperationException($"嵌套解压已达到最大层数 {_maxNestingLevel}，在第 {depth} 层仍检测到可继续解压的内容。临时文件已保留（Debug 构建）。");

                FileInfo nextFile = extractedFiles.Count == 1
                    ? extractedFiles[0]
                    : SelectFirstVolume(extractedFiles);
                Console.WriteLine($"🔍 检测到唯一文件或分卷压缩包，继续探测第 {depth + 1} 层...");
                await ProcessFileAsync(nextFile, effectivePassword, depth + 1, isOriginal: false, cancellationToken);
            }
            else
            {
                MoveFilesToOutput(extractionDir, _outputDir);
                Console.WriteLine($"✅ 已解压到: {_outputDir.FullName}");
            }

#if DEBUG
            completed = true;
#endif
            return true;
        }
        finally
        {
#if DEBUG
            if (completed)
                TryDeleteDirectory(extractionDir);
#else
            TryDeleteDirectory(extractionDir);
#endif
        }
    }

    private string? TryExtract(
        FileInfo archiveFile,
        DirectoryInfo outputDirectory,
        IReadOnlyList<string> passwords,
        CancellationToken cancellationToken)
    {
        using var progress = new ConsoleProgressReporter();
        FileInfo[] volumeParts = ArchiveFactory.GetFileParts(archiveFile.FullName)
            .Select(path => new FileInfo(path))
            .ToArray();
        bool isMultiVolume = volumeParts.Length > 1;
        if (isMultiVolume)
        {
            Exception? volumeError = null;
            foreach (string password in passwords)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    ClearDirectory(outputDirectory);
                    progress.SetStep($"解压分卷 {volumeParts[0].Name}");
                    ExtractVolumeArchive(volumeParts, outputDirectory.FullName, password, progress);
                    progress.EndLine();
                    Console.WriteLine($"📦 使用 SharpCompress 解压 {volumeParts.Length} 个分卷...");
                    Console.WriteLine($"✅ 解压成功 (密码: {(string.IsNullOrEmpty(password) ? "(空)" : password)})");
                    return password;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    volumeError = ex;
                }
            }

            throw new InvalidDataException($"SharpCompress 无法解压分卷文件 \"{archiveFile.Name}\"。", volumeError);
        }

        Exception? lastError = null;
        string? directPassword = TryExtractAtOffset(
            archiveFile, 0, outputDirectory, passwords, cancellationToken, progress, out lastError);
        if (directPassword != null)
        {
            progress.EndLine();
            Console.WriteLine("📦 SharpCompress 自动识别并解压标准压缩包。");
            Console.WriteLine($"✅ 解压成功 (密码: {(string.IsNullOrEmpty(directPassword) ? "(空)" : directPassword)})");
            return directPassword;
        }

        List<long> stegoOffsets = FindSteganographyOffsets(archiveFile.FullName, cancellationToken)
            .Where(offset => offset > 0)
            .ToList();
        if (stegoOffsets.Count == 0)
            return null;

        Console.WriteLine($"🔎 SharpCompress 未能从文件起始处识别；找到 {stegoOffsets.Count} 个 ZIP/7z/RAR 隐写候选位置。");
        string? effectivePassword = null;
        int extractedArchiveCount = 0;
        foreach (long offset in stegoOffsets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateDirectory = new DirectoryInfo(Path.Combine(outputDirectory.FullName, Path.GetRandomFileName()));
            candidateDirectory.Create();
            string? stegoPassword;
            try
            {
                stegoPassword = TryExtractAtOffset(
                    archiveFile, offset, candidateDirectory, passwords, cancellationToken, progress, out Exception? offsetError);
                lastError = offsetError ?? lastError;
                if (stegoPassword != null)
                {
                    List<FileInfo> candidateFiles = candidateDirectory.GetFiles("*", SearchOption.AllDirectories).ToList();
                    if (candidateFiles.Count > 0)
                    {
                        MoveFilesToOutput(candidateDirectory, outputDirectory);
                        extractedArchiveCount++;
                        effectivePassword ??= stegoPassword;
                        ConsoleHelper.Debug($"偏移 {offset} 的压缩内容已合并（{candidateFiles.Count} 个文件）。");
                    }
                }
            }
            finally
            {
                TryDeleteDirectory(candidateDirectory);
            }

            if (stegoPassword == null)
                progress.SetStep($"候选偏移 {offset} 失败，继续搜索");
        }

        if (extractedArchiveCount > 0)
        {
            progress.EndLine();
            Console.WriteLine($"✅ 共解出 {extractedArchiveCount} 个隐写压缩流中的文件。");
            return effectivePassword;
        }

        if (HasSteganographySignatureAtStart(archiveFile.FullName))
        {
            string detail = lastError == null ? string.Empty : $" 最后错误: {lastError.GetType().Name}: {lastError.Message}";
            throw new InvalidDataException($"SharpCompress 无法解压标准压缩包 \"{archiveFile.Name}\"（已尝试 {passwords.Count} 个密码）。{detail}", lastError);
        }

        Console.WriteLine($"📄 找到的 ZIP/7z/RAR 候选均无法由 SharpCompress 打开，保留原始文件不变: {archiveFile.Name}");
        return null;
    }

    private static bool HasSteganographySignatureAtStart(string filePath)
    {
        using var stream = OpenArchiveFile(filePath);
        int maxSignatureLength = SteganographySignatures.Max(signature => signature.Signature.Length);
        byte[] header = new byte[maxSignatureLength];
        int bytesRead = 0;
        while (bytesRead < header.Length)
        {
            int read = stream.Read(header, bytesRead, header.Length - bytesRead);
            if (read == 0)
                break;
            bytesRead += read;
        }

        return SteganographySignatures.Any(signature => header.AsSpan(0, bytesRead).StartsWith(signature.Signature));
    }

    private static string? TryExtractAtOffset(
        FileInfo archiveFile,
        long offset,
        DirectoryInfo outputDirectory,
        IReadOnlyList<string> passwords,
        CancellationToken cancellationToken,
        ConsoleProgressReporter progress,
        out Exception? lastError)
    {
        lastError = null;
        foreach (string password in passwords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ClearDirectory(outputDirectory);
                progress.SetStep($"读取归档 {archiveFile.Name} ({offset})");
                ExtractWithReader(archiveFile.FullName, offset, outputDirectory.FullName, password, progress);
                return password;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
            }

            try
            {
                ClearDirectory(outputDirectory);
                progress.SetStep($"随机访问解压 {archiveFile.Name} ({offset})");
                ExtractWithArchive(archiveFile.FullName, offset, outputDirectory.FullName, password, progress);
                return password;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
            }
        }

        return null;
    }

    private static void ExtractVolumeArchive(
        IReadOnlyList<FileInfo> volumeParts,
        string outputDirectory,
        string? password,
        ConsoleProgressReporter progress)
    {
        using var archive = ArchiveFactory.OpenArchive(volumeParts, CreateReaderOptions(password));
        var entries = archive.Entries.ToList();
        int expectedFileCount = entries.Count(entry => !entry.IsDirectory);
        if (expectedFileCount == 0)
            throw new InvalidDataException("压缩分卷中没有可解压的文件。");

        progress.SetStep($"解压分卷 {volumeParts[0].Name}", GetTotalSize(entries.Where(entry => !entry.IsDirectory)));
        int extractedFileCount = ExtractArchiveEntries(entries, outputDirectory, progress);
        if (extractedFileCount != expectedFileCount)
            throw new InvalidDataException($"分卷解压只处理了 {extractedFileCount}/{expectedFileCount} 个文件条目。");
        progress.CompleteStep();
    }

    private static void ExtractWithReader(
        string archivePath,
        long offset,
        string outputDirectory,
        string? password,
        ConsoleProgressReporter progress)
    {
        (int expectedFileCount, long totalBytes) = GetArchiveMetrics(archivePath, offset, password, progress);
        progress.SetStep($"解压 {Path.GetFileName(archivePath)}", totalBytes);
        using var fileStream = OpenArchiveFile(archivePath);
        using Stream source = offset == 0 ? fileStream : new OffsetReadStream(fileStream, offset);
        var readerOptions = CreateReaderOptions(password);

        using var reader = ReaderFactory.OpenReader(source, readerOptions);
        int extractedFileCount = 0;
        while (reader.MoveToNextEntry())
        {
            string? entryKey = reader.Entry.Key;
            if (reader.Entry.IsDirectory)
            {
                string directoryPath = GetSafeOutputPath(outputDirectory, entryKey);
                Directory.CreateDirectory(directoryPath);
                continue;
            }

            if (string.IsNullOrWhiteSpace(entryKey))
            {
                entryKey = Path.GetFileNameWithoutExtension(archivePath);
                if (string.IsNullOrWhiteSpace(entryKey))
                    entryKey = "decompressed-content";
            }

            string destinationPath = GetSafeOutputPath(outputDirectory, entryKey);
            string? destinationDirectory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destinationDirectory))
                Directory.CreateDirectory(destinationDirectory);

            using var outputStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            using var entryStream = reader.OpenEntryStream();
            CopyEntryWithProgress(entryStream, outputStream, entryKey, reader.Entry.Size, progress);
            extractedFileCount++;
        }

        if (extractedFileCount == 0)
            throw new InvalidDataException("候选偏移处没有可解压的文件。");
        if (extractedFileCount != expectedFileCount)
            throw new InvalidDataException($"流式解压只处理了 {extractedFileCount}/{expectedFileCount} 个文件条目。");
        progress.CompleteStep();
    }

    private static void ExtractWithArchive(
        string archivePath,
        long offset,
        string outputDirectory,
        string? password,
        ConsoleProgressReporter progress)
    {
        using var fileStream = OpenArchiveFile(archivePath);
        using Stream source = offset == 0 ? fileStream : new OffsetReadStream(fileStream, offset);
        source.Position = 0;

        using var archive = ArchiveFactory.OpenArchive(source, CreateReaderOptions(password));
        var entries = archive.Entries.ToList();
        int expectedFileCount = entries.Count(entry => !entry.IsDirectory);
        if (expectedFileCount == 0)
            throw new InvalidDataException("候选偏移处没有可解压的文件。");

        progress.SetStep($"解压 {Path.GetFileName(archivePath)}", GetTotalSize(entries.Where(entry => !entry.IsDirectory)));
        int extractedFileCount = ExtractArchiveEntries(entries, outputDirectory, progress);
        if (extractedFileCount != expectedFileCount)
            throw new InvalidDataException($"随机访问解压只处理了 {extractedFileCount}/{expectedFileCount} 个文件条目。");
        progress.CompleteStep();
    }

    private static (int FileCount, long TotalBytes) GetArchiveMetrics(string archivePath, long offset, string? password, ConsoleProgressReporter progress)
    {
        progress.SetStep($"读取归档目录 {Path.GetFileName(archivePath)}");
        using var fileStream = OpenArchiveFile(archivePath);
        using Stream source = offset == 0 ? fileStream : new OffsetReadStream(fileStream, offset);
        source.Position = 0;

        using var archive = ArchiveFactory.OpenArchive(source, CreateReaderOptions(password));
        var entries = archive.Entries.Where(entry => !entry.IsDirectory).ToList();
        return (entries.Count, GetTotalSize(entries));
    }

    private static long GetTotalSize(IEnumerable<SharpCompress.Archives.IArchiveEntry> entries) =>
        entries.Sum(entry => Math.Max(0, entry.Size));

    private static int ExtractArchiveEntries(
        IEnumerable<SharpCompress.Archives.IArchiveEntry> entries,
        string outputDirectory,
        ConsoleProgressReporter progress)
    {
        int extractedFileCount = 0;
        foreach (var entry in entries)
        {
            string destinationPath = GetSafeOutputPath(outputDirectory, entry.Key);
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            string? destinationDirectory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destinationDirectory))
                Directory.CreateDirectory(destinationDirectory);

            using var outputStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            using var entryStream = entry.OpenEntryStream();
            CopyEntryWithProgress(entryStream, outputStream, entry.Key, entry.Size, progress);
            extractedFileCount++;
        }

        return extractedFileCount;
    }

    private static void CopyEntryWithProgress(
        Stream source,
        Stream destination,
        string entryPath,
        long entrySize,
        ConsoleProgressReporter progress)
    {
        byte[] buffer = new byte[1024 * 1024];
        long bytesCopied = 0;
        int bytesRead;
        while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            destination.Write(buffer, 0, bytesRead);
            bytesCopied += bytesRead;
            progress.Report(new ProgressReport(entryPath, bytesCopied, entrySize >= 0 ? entrySize : null));
        }

        if (entrySize >= 0 && bytesCopied != entrySize)
            throw new InvalidDataException($"条目 {entryPath} 解压大小不符：期望 {entrySize} 字节，实际 {bytesCopied} 字节。");
    }

    private static string GetSafeOutputPath(string outputDirectory, string entryPath)
    {
        string rootPath = Path.GetFullPath(outputDirectory);
        string normalizedEntryPath = entryPath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        string destinationPath = Path.GetFullPath(Path.Combine(rootPath, normalizedEntryPath));
        string rootPrefix = Path.EndsInDirectorySeparator(rootPath)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;

        if (!destinationPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"压缩包条目路径超出输出目录: {entryPath}");

        return destinationPath;
    }

    private static FileStream OpenArchiveFile(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        bufferSize: 1024 * 1024,
        FileOptions.RandomAccess);

    private static ReaderOptions CreateReaderOptions(string? password) => new()
    {
        Password = password,
        LeaveStreamOpen = true,
        ArchiveEncoding = new ArchiveEncoding { Default = Encoding.UTF8 }
    };

    private static List<long> FindSteganographyOffsets(string filePath, CancellationToken cancellationToken)
    {
        using var stream = OpenArchiveFile(filePath);
        const int chunkSize = 1024 * 1024;
        int overlapSize = SteganographySignatures.Max(signature => signature.Signature.Length) - 1;
        byte[] buffer = new byte[chunkSize + overlapSize];
        int carry = 0;
        var offsetsByPriority = new Dictionary<int, HashSet<long>>();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, carry, chunkSize);
            if (read == 0)
                break;

            int totalBytes = carry + read;
            long bufferOffset = stream.Position - totalBytes;
            ReadOnlySpan<byte> data = buffer.AsSpan(0, totalBytes);

            foreach (var signatureInfo in SteganographySignatures)
            {
                byte[] signature = signatureInfo.Signature;
                int searchOffset = 0;
                while (searchOffset <= data.Length - signature.Length)
                {
                    int relativeIndex = data[searchOffset..].IndexOf(signature);
                    if (relativeIndex < 0)
                        break;

                    int index = searchOffset + relativeIndex;
                    int priority = signatureInfo.Priority;
                    if (!offsetsByPriority.TryGetValue(priority, out HashSet<long>? offsets))
                    {
                        offsets = new HashSet<long>();
                        offsetsByPriority.Add(priority, offsets);
                    }
                    offsets.Add(bufferOffset + index);
                    searchOffset = index + 1;
                }
            }


            carry = Math.Min(overlapSize, totalBytes);
            data[^carry..].CopyTo(buffer);
        }

        return offsetsByPriority
            .OrderBy(group => group.Key)
            .SelectMany(group => group.Value.Order())
            .ToList();
    }


    private static bool IsVolumeSet(IReadOnlyCollection<FileInfo> files)
    {
        if (files.Count < 2)
            return false;

        string[] names = files.Select(file => file.Name).ToArray();
        return names.All(name => IsVolumeFileName(name, names));
    }

    private static bool IsVolumeFileName(string name, IReadOnlyCollection<string> allNames)
    {
        if (PartVolumePattern.IsMatch(name) || VolVolumePattern.IsMatch(name) || NumberedVolumePattern.IsMatch(name) || SideVolumePattern.IsMatch(name))
            return true;

        string extension = Path.GetExtension(name);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return allNames.Any(other => other.StartsWith(baseName + ".z", StringComparison.OrdinalIgnoreCase) && SideVolumePattern.IsMatch(other));
        if (extension.Equals(".rar", StringComparison.OrdinalIgnoreCase))
            return allNames.Any(other => other.StartsWith(baseName + ".r", StringComparison.OrdinalIgnoreCase) && SideVolumePattern.IsMatch(other));
        if (extension.Equals(".7z", StringComparison.OrdinalIgnoreCase))
            return allNames.Any(other => other.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) && NumberedVolumePattern.IsMatch(other));

        return false;
    }

    private static FileInfo SelectFirstVolume(IReadOnlyList<FileInfo> files)
    {
        return files.FirstOrDefault(file => !IsNonFirstVolume(file.Name)) ?? files[0];
    }

    private static bool IsNonFirstVolume(string fileName)
    {
        Match partMatch = PartVolumePattern.Match(fileName);
        if (partMatch.Success && int.TryParse(partMatch.Groups["number"].Value, out int partNumber))
            return partNumber > 1;

        Match volMatch = VolVolumePattern.Match(fileName);
        if (volMatch.Success && int.TryParse(volMatch.Groups["number"].Value, out int volNumber))
            return volNumber > 1;

        Match numberedMatch = NumberedVolumePattern.Match(fileName);
        if (numberedMatch.Success && int.TryParse(numberedMatch.Groups["number"].Value, out int numberedPart))
            return numberedPart > 1;

        return SideVolumePattern.IsMatch(fileName);
    }

    private void DeleteOriginalFiles(FileInfo originalFile)
    {
        foreach (FileInfo file in GetOriginalVolumeFiles(originalFile))
        {
            if (!file.Exists)
                continue;

            file.Delete();
            Console.WriteLine($"🗑️ 已删除原始文件: {file.Name}");
        }
    }

    private static IEnumerable<FileInfo> GetOriginalVolumeFiles(FileInfo originalFile)
    {
        yield return originalFile;
        string directory = originalFile.DirectoryName ?? ".";
        string name = originalFile.Name;

        Match partMatch = PartVolumePattern.Match(name);
        Match volMatch = VolVolumePattern.Match(name);
        if (partMatch.Success || volMatch.Success)
        {
            int volumeMarkerIndex = partMatch.Success ? partMatch.Index : volMatch.Index;
            string prefix = name[..volumeMarkerIndex];
            string marker = partMatch.Success ? @"\.part\d+" : @"\.vol\d+";
            string extension = Regex.Escape(Path.GetExtension(name));
            foreach (string path in Directory.GetFiles(directory).Where(path => Regex.IsMatch(Path.GetFileName(path), "^" + Regex.Escape(prefix) + marker + extension + "$", RegexOptions.IgnoreCase)))
                yield return new FileInfo(path);
        }
        else if (name.EndsWith(".001", StringComparison.OrdinalIgnoreCase))
        {
            string prefix = name[..^4];
            foreach (string path in Directory.GetFiles(directory).Where(path => Regex.IsMatch(Path.GetFileName(path), "^" + Regex.Escape(prefix) + @"\.\d{3}$", RegexOptions.IgnoreCase)))
                yield return new FileInfo(path);
        }
        else if (Path.GetExtension(name).Equals(".zip", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(name).Equals(".rar", StringComparison.OrdinalIgnoreCase))
        {
            string prefix = Path.GetFileNameWithoutExtension(name);
            string sidePrefix = prefix + (Path.GetExtension(name).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? ".z" : ".r");
            foreach (string path in Directory.GetFiles(directory).Where(path => Path.GetFileName(path).StartsWith(sidePrefix, StringComparison.OrdinalIgnoreCase) && SideVolumePattern.IsMatch(Path.GetFileName(path))))
                yield return new FileInfo(path);
        }
    }

    private static void MoveFilesToOutput(DirectoryInfo source, DirectoryInfo target)
    {
        foreach (FileInfo file in source.GetFiles("*", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(source.FullName, file.FullName);
            string destination = Path.Combine(target.FullName, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            file.MoveTo(destination, overwrite: true);
        }
    }

    private static void MoveFileToOutput(FileInfo sourceFile, DirectoryInfo targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory.FullName);
        string destination = Path.Combine(targetDirectory.FullName, sourceFile.Name);
        int suffix = 1;
        while (File.Exists(destination))
        {
            string extension = Path.GetExtension(sourceFile.Name);
            string baseName = Path.GetFileNameWithoutExtension(sourceFile.Name);
            destination = Path.Combine(targetDirectory.FullName, $"{baseName} ({suffix++}){extension}");
        }

        sourceFile.MoveTo(destination);
    }

    private static void ClearDirectory(DirectoryInfo directory)
    {
        foreach (FileInfo file in directory.GetFiles())
            file.Delete();
        foreach (DirectoryInfo subdirectory in directory.GetDirectories())
            subdirectory.Delete(recursive: true);
    }

    private static void TryDeleteDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists)
            return;

        try
        {
            directory.Delete(recursive: true);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"⚠️ 无法清理临时目录 {directory.FullName}: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"⚠️ 无法清理临时目录 {directory.FullName}: {ex.Message}");
        }
    }
}

internal sealed class OffsetReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _offset;
    private long _position;

    public OffsetReadStream(Stream inner, long offset)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (!inner.CanSeek)
            throw new ArgumentException("源文件流必须支持随机访问。", nameof(inner));
        if (offset < 0 || offset > inner.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        _offset = offset;
        _inner.Position = offset;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length - _offset;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > Length)
                throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
            _inner.Position = _offset + value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        _inner.Position = _offset + _position;
        int read = _inner.Read(buffer, offset, count);
        _position += read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        _inner.Position = _offset + _position;
        int read = _inner.Read(buffer);
        _position += read;
        return read;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _inner.Position = _offset + _position;
        return ReadAsyncCore(buffer, cancellationToken);
    }

    private async ValueTask<int> ReadAsyncCore(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        Position = position;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { }
}
