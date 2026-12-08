using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace WorkLogLite
{
    internal static class ExchangePackage
    {
        private const int FormatVersion = 2;
        private const int ManifestLimit = 16 * 1024;
        private const int DataLimit = 32 * 1024 * 1024;
        private const string ManifestName = "manifest.json";
        private const string DataName = "data.json";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        [DataContract]
        private sealed class Manifest
        {
            [DataMember(IsRequired=true)] public int FormatVersion;
            [DataMember(IsRequired=true)] public string SoftwareVersion;
            [DataMember(IsRequired=true)] public string ExportedAt;
            [DataMember(IsRequired=true)] public string DataSha256;
        }

        public static string SoftwareVersion { get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(); } }

        public static void Write(string path, ExchangeData data)
        {
            ExchangeData.Require(string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase), "导出文件必须使用 .zip 扩展名。");
            data.Validate();
            byte[] payload = Serialize(data);
            ExchangeData.Require(payload.Length <= DataLimit, "导出数据超出当前格式的 32 MiB 上限。");
            byte[] manifest = Serialize(new Manifest { FormatVersion = FormatVersion, SoftwareVersion = SoftwareVersion,
                ExportedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), DataSha256 = Digest(payload) });
            string scratch = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                    {
                        WriteEntry(zip, ManifestName, manifest);
                        WriteEntry(zip, DataName, payload);
                    }
                    output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(scratch, path, null);
                else File.Move(scratch, path);
            }
            finally
            {
                if (File.Exists(scratch)) File.Delete(scratch);
            }
        }

        public static ExchangeData Read(string path)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ExchangeData.Require(input.Length <= DataLimit + 1024 * 1024, "压缩包超出大小限制。");
                using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
                {
                    // Fixed names only. Entries are streamed and never extracted to disk.
                    ExchangeData.Require(zip.Entries.Count == 2 && zip.GetEntry(ManifestName) != null &&
                        zip.GetEntry(DataName) != null, "数据包只能包含 manifest.json 和 data.json。");
                    Manifest manifest = Deserialize<Manifest>(ReadEntry(zip.GetEntry(ManifestName), ManifestLimit));
                    ExchangeData.Require(manifest != null && (manifest.FormatVersion == 1 || manifest.FormatVersion == FormatVersion),
                        "不支持此数据交换格式版本。");
                    Version software;
                    ExchangeData.Require(Version.TryParse(manifest.SoftwareVersion, out software), "导出软件版本无效。");
                    ExchangeData.Timestamp(manifest.ExportedAt);
                    byte[] payload = ReadEntry(zip.GetEntry(DataName), DataLimit);
                    ExchangeData.Require(string.Equals(Digest(payload), manifest.DataSha256, StringComparison.OrdinalIgnoreCase),
                        "数据完整性校验失败。");
                    ExchangeData data;
                    if (manifest.FormatVersion == 1)
                    {
                        var legacy = Deserialize<ExchangeDataV1>(payload);
                        data = legacy == null ? null : legacy.Upgrade();
                    }
                    else data = Deserialize<ExchangeData>(payload);
                    ExchangeData.Require(data != null, "数据正文为空。");
                    data.Validate();
                    return data;
                }
            }
        }

        private static byte[] Serialize<T>(T value)
        {
            using (var stream = new MemoryStream())
            {
                Serializer(typeof(T)).WriteObject(stream, value);
                return stream.ToArray();
            }
        }

        private static T Deserialize<T>(byte[] bytes)
        {
            StrictUtf8.GetCharCount(bytes);
            var quotas = new XmlDictionaryReaderQuotas { MaxDepth = 20, MaxStringContentLength = DataLimit,
                MaxArrayLength = DataLimit, MaxBytesPerRead = 16384, MaxNameTableCharCount = 16384 };
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, quotas))
            {
                reader.MoveToContent();
                VerifyJsonTypes(reader, typeof(T), new Dictionary<Type, Dictionary<string, Type>>());
                ExchangeData.Require(reader.MoveToContent() == XmlNodeType.None, "JSON 正文末尾包含额外数据。");
            }
            using (var stream = new MemoryStream(bytes, false))
                return (T)Serializer(typeof(T)).ReadObject(stream);
        }

        private static void VerifyJsonTypes(XmlReader reader, Type expected,
            Dictionary<Type, Dictionary<string, Type>> fields)
        {
            ExchangeData.Require(reader.NodeType == XmlNodeType.Element, "JSON 值无效。");
            string kind = reader.GetAttribute("type");
            Type underlying = Nullable.GetUnderlyingType(expected);
            if (kind == "null")
            {
                ExchangeData.Require(!expected.IsValueType || underlying != null, "必填 JSON 值为空。");
                reader.Skip();
                return;
            }
            expected = underlying ?? expected;
            bool list = expected.IsArray || (expected.IsGenericType && expected.GetGenericTypeDefinition() == typeof(List<>));
            string required = expected == typeof(int) ? "number" : expected == typeof(bool) ? "boolean"
                : expected == typeof(string) || expected == typeof(Guid) ? "string" : list ? "array" : "object";
            ExchangeData.Require(kind == required, "JSON 字段类型不匹配：" + reader.LocalName);
            if (required != "array" && required != "object")
            {
                reader.ReadElementContentAsString();
                return;
            }

            Dictionary<string, Type> members = null;
            HashSet<string> seen = null;
            if (!list)
            {
                if (!fields.TryGetValue(expected, out members))
                {
                    members = new Dictionary<string, Type>(StringComparer.Ordinal);
                    foreach (FieldInfo member in expected.GetFields(BindingFlags.Public | BindingFlags.Instance))
                        if (Attribute.IsDefined(member, typeof(DataMemberAttribute))) members.Add(member.Name, member.FieldType);
                    fields.Add(expected, members);
                }
                seen = new HashSet<string>(StringComparer.Ordinal);
            }
            bool empty = reader.IsEmptyElement;
            reader.ReadStartElement();
            if (!empty)
            {
                while (reader.MoveToContent() == XmlNodeType.Element)
                {
                    Type element;
                    if (list) element = expected.IsArray ? expected.GetElementType() : expected.GetGenericArguments()[0];
                    else
                    {
                        string name = reader.LocalName;
                        ExchangeData.Require(members.TryGetValue(name, out element) && seen.Add(name),
                            "未知或重复的 JSON 字段：" + name);
                    }
                    VerifyJsonTypes(reader, element, fields);
                }
                reader.ReadEndElement();
            }
            if (!list) ExchangeData.Require(seen.Count == members.Count, "JSON 缺少必要字段。");
        }

        private static DataContractJsonSerializer Serializer(Type type)
        {
            return new DataContractJsonSerializer(type, new DataContractJsonSerializerSettings
            {
                MaxItemsInObjectGraph = 1000000
            });
        }

        private static string Digest(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] value)
        {
            using (var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
                stream.Write(value, 0, value.Length);
        }

        private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
        {
            ExchangeData.Require(entry.Length <= limit, "包内文件超出解压大小限制。");
            using (var source = entry.Open())
            using (var result = new MemoryStream())
            {
                var buffer = new byte[16384];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ExchangeData.Require(result.Length + read <= limit, "包内文件实际大小超出限制。");
                    result.Write(buffer, 0, read);
                }
                ExchangeData.Require(result.Length == entry.Length, "包内文件长度不一致。");
                return result.ToArray();
            }
        }
    }
}
