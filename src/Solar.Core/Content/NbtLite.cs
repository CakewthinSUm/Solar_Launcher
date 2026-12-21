using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Solar.Core.Content;

/// <summary>Minecraft <c>level.dat</c> 中提取出的常用存档信息。</summary>
internal sealed record LevelDatInfo(
    string? LevelName,
    string? VersionName,
    int? GameType,
    int? Difficulty,
    bool Hardcore,
    bool? AllowCommands,
    long? LastPlayedMs,
    long? Seed);

/// <summary>
/// 轻量只读 NBT 解析器（仅服务于读取存档 <c>level.dat</c> 的 <c>Data</c> 复合标签），
/// 避免为读几个字段引入第三方 NBT 依赖。
/// </summary>
internal static class NbtLite
{
    private const int MaxDepth = 32;
    private const int MaxListLength = 100_000;
    private const int MaxArrayBytes = 16 * 1024 * 1024;

    private const byte TagEnd = 0;
    private const byte TagByte = 1;
    private const byte TagShort = 2;
    private const byte TagInt = 3;
    private const byte TagLong = 4;
    private const byte TagFloat = 5;
    private const byte TagDouble = 6;
    private const byte TagByteArray = 7;
    private const byte TagString = 8;
    private const byte TagList = 9;
    private const byte TagCompound = 10;
    private const byte TagIntArray = 11;
    private const byte TagLongArray = 12;

    public static LevelDatInfo? TryReadLevelDat(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            CopyBounded(gzip, ms, maxBytes: 8 * 1024 * 1024);
            ms.Position = 0;

            var reader = new NbtReader(ms);
            return reader.ReadLevelDat();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void CopyBounded(Stream source, Stream destination, int maxBytes)
    {
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("level.dat 解压后体积超出安全上限。");
            }

            destination.Write(buffer, 0, read);
        }
    }

    private sealed class NbtReader(Stream stream)
    {
        private string? _levelName;
        private string? _versionName;
        private int? _gameType;
        private int? _difficulty;
        private bool _hardcore;
        private bool? _allowCommands;
        private long? _lastPlayedMs;
        private long? _seed;

        public LevelDatInfo? ReadLevelDat()
        {
            var rootType = ReadTagType();
            if (rootType != TagCompound)
            {
                return null;
            }

            // 根复合标签的名称（通常为空字符串）
            _ = ReadString();
            ReadRootCompound();

            return new LevelDatInfo(
                _levelName,
                _versionName,
                _gameType,
                _difficulty,
                _hardcore,
                _allowCommands,
                _lastPlayedMs,
                _seed);
        }

        private void ReadRootCompound()
        {
            while (true)
            {
                var type = ReadTagType();
                if (type == TagEnd)
                {
                    return;
                }

                var name = ReadString();
                if (name == "Data" && type == TagCompound)
                {
                    ReadDataCompound();
                }
                else
                {
                    SkipPayload(type, depth: 1);
                }
            }
        }

        private void ReadDataCompound()
        {
            while (true)
            {
                var type = ReadTagType();
                if (type == TagEnd)
                {
                    return;
                }

                var name = ReadString();
                switch (name)
                {
                    case "LevelName" when type == TagString:
                        _levelName = ReadString();
                        break;
                    case "GameType" when type == TagInt:
                        _gameType = ReadInt32();
                        break;
                    case "Difficulty" when type == TagByte:
                        _difficulty = ReadByte();
                        break;
                    case "Difficulty" when type == TagInt:
                        _difficulty = ReadInt32();
                        break;
                    case "hardcore" when type == TagByte:
                        _hardcore = ReadByte() != 0;
                        break;
                    case "allowCommands" when type == TagByte:
                        _allowCommands = ReadByte() != 0;
                        break;
                    case "LastPlayed" when type == TagLong:
                        _lastPlayedMs = ReadInt64();
                        break;
                    case "RandomSeed" when type == TagLong:
                        _seed ??= ReadInt64();
                        break;
                    case "Version" when type == TagCompound:
                        ReadVersionCompound();
                        break;
                    case "WorldGenSettings" when type == TagCompound:
                        ReadWorldGenSettingsCompound();
                        break;
                    default:
                        SkipPayload(type, depth: 2);
                        break;
                }
            }
        }

        private void ReadVersionCompound()
        {
            while (true)
            {
                var type = ReadTagType();
                if (type == TagEnd)
                {
                    return;
                }

                var name = ReadString();
                if (name == "Name" && type == TagString)
                {
                    _versionName = ReadString();
                }
                else
                {
                    SkipPayload(type, depth: 3);
                }
            }
        }

        private void ReadWorldGenSettingsCompound()
        {
            while (true)
            {
                var type = ReadTagType();
                if (type == TagEnd)
                {
                    return;
                }

                var name = ReadString();
                if (name == "seed" && type == TagLong)
                {
                    _seed = ReadInt64();
                }
                else
                {
                    SkipPayload(type, depth: 3);
                }
            }
        }

        private void SkipPayload(byte type, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("NBT 嵌套过深。");
            }

            switch (type)
            {
                case TagEnd:
                    return;
                case TagByte:
                    SkipBytes(1);
                    return;
                case TagShort:
                    SkipBytes(2);
                    return;
                case TagInt:
                case TagFloat:
                    SkipBytes(4);
                    return;
                case TagLong:
                case TagDouble:
                    SkipBytes(8);
                    return;
                case TagByteArray:
                {
                    var len = ReadInt32();
                    ValidateLength(len, 1);
                    SkipBytes(len);
                    return;
                }
                case TagString:
                {
                    var len = ReadUInt16();
                    SkipBytes(len);
                    return;
                }
                case TagList:
                {
                    var elemType = ReadTagType();
                    var count = ReadInt32();
                    if (count < 0 || count > MaxListLength)
                    {
                        throw new InvalidDataException("NBT 列表长度异常。");
                    }

                    for (var i = 0; i < count; i++)
                    {
                        SkipPayload(elemType, depth + 1);
                    }

                    return;
                }
                case TagCompound:
                {
                    while (true)
                    {
                        var childType = ReadTagType();
                        if (childType == TagEnd)
                        {
                            return;
                        }

                        _ = ReadString();
                        SkipPayload(childType, depth + 1);
                    }
                }
                case TagIntArray:
                {
                    var len = ReadInt32();
                    ValidateLength(len, 4);
                    SkipBytes(len * 4);
                    return;
                }
                case TagLongArray:
                {
                    var len = ReadInt32();
                    ValidateLength(len, 8);
                    SkipBytes(len * 8);
                    return;
                }
                default:
                    throw new InvalidDataException($"未知 NBT 标签类型：{type}");
            }
        }

        private static void ValidateLength(int count, int elementSize)
        {
            if (count < 0 || (long)count * elementSize > MaxArrayBytes)
            {
                throw new InvalidDataException("NBT 数组长度异常。");
            }
        }

        private byte ReadTagType()
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                throw new EndOfStreamException();
            }

            return (byte)value;
        }

        private byte ReadByte() => ReadTagType();

        private ushort ReadUInt16()
        {
            Span<byte> buf = stackalloc byte[2];
            stream.ReadExactly(buf);
            return BinaryPrimitives.ReadUInt16BigEndian(buf);
        }

        private int ReadInt32()
        {
            Span<byte> buf = stackalloc byte[4];
            stream.ReadExactly(buf);
            return BinaryPrimitives.ReadInt32BigEndian(buf);
        }

        private long ReadInt64()
        {
            Span<byte> buf = stackalloc byte[8];
            stream.ReadExactly(buf);
            return BinaryPrimitives.ReadInt64BigEndian(buf);
        }

        private string ReadString()
        {
            var len = ReadUInt16();
            if (len == 0)
            {
                return "";
            }

            var buf = new byte[len];
            stream.ReadExactly(buf);
            return Encoding.UTF8.GetString(buf);
        }

        private void SkipBytes(int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (stream.CanSeek)
            {
                if (stream.Position + count > stream.Length)
                {
                    throw new EndOfStreamException();
                }

                stream.Position += count;
                return;
            }

            Span<byte> scratch = stackalloc byte[Math.Min(count, 256)];
            var remaining = count;
            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, scratch.Length);
                var read = stream.Read(scratch[..toRead]);
                if (read == 0)
                {
                    throw new EndOfStreamException();
                }

                remaining -= read;
            }
        }
    }
}
