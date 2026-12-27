using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        // Local matching contraptions use the host's own file via SHA-256.
        // Non-matching contraptions transfer a strict, whitelisted, Deflate-compressed ObjectState[]
        // representation (never raw Ceras bytes) and reconstruct via PPG's native ObjectStateConverter.
        const byte BuildFormatVersion = 2;
        const int MaxBuildRoots = MaxWorldItems;
        const int MaxBuildChildrenPerRoot = 1024;
        const int MaxBuildTotalChildren = 16384;
        const int MaxBuildComponentsPerNode = 256;
        const int MaxBuildTotalComponents = 32768;
        const int MaxBuildMembersPerComponent = 128;
        const int MaxBuildStringLength = 1024;
        const int MaxBuildNameLength = 256;
        const int MaxBuildArrayLength = 1024;
        const int MaxBuildPacketBytes = 2 * 1024 * 1024;
        const int MaxBuildDecompressedBytes = 16 * 1024 * 1024;
        const int SinglePasteMaxBytes = 245760;
        const int PasteChunkSize = 200 * 1024;
        const int MaxPasteChunks = 16;
        const float MaxBuildFiniteMagnitude = 1e6f;

        sealed class PasteTransfer
        {
            public int totalLen, chunkCount, received;
            public byte[][] chunks;
            public float startedAt;
        }
        static uint pasteTransferSerial;

        enum BuildValueTag : byte
        {
            Null = 0,
            Bool = 1,
            Byte = 2,
            SByte = 3,
            Int16 = 4,
            UInt16 = 5,
            Int32 = 6,
            UInt32 = 7,
            Int64 = 8,
            UInt64 = 9,
            Single = 10,
            Double = 11,
            String = 12,
            Guid = 13,
            Vector2 = 14,
            Vector3 = 15,
            Vector4 = 16,
            Color = 17,
            Color32 = 18,
            Quaternion = 19,
            Enum = 20,
            Array = 21,
            LayerMask = 22,
            OptionalInt = 23,
            OptionalFloat = 24,
            Vector2Int = 25,
            Vector3Int = 26,
            Bounds = 27,
            Rect = 28,
            Struct = 29
        }

        // Small game structs saved inside components, sent field by field. The index is the wire format, so
        // only add to the end. Without the first, people arrive with no blood and die on the spot.
        static readonly Type[] BuildStructs = { typeof(BloodContainer.SerialisableDistribution),
                                                typeof(SharpAxis), typeof(ExplosionCreator.ExplosionParameters) };
        static readonly FieldInfo[][] buildStructFields =
            BuildStructs.Select(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public)
                                         .OrderBy(f => f.Name, StringComparer.Ordinal)
                                         .ToArray())
                .ToArray();

        static readonly Assembly GameAssembly = typeof(PhysicalBehaviour).Assembly;
        static readonly Dictionary<string, Type> buildMonoCache = new Dictionary<string, Type>();
        static readonly Dictionary<string, Type> buildRefCache = new Dictionary<string, Type>();
        static readonly Dictionary<string, Type> buildEnumCache = new Dictionary<string, Type>();
        static Assembly[] buildAllowedAssemblies;
        static HashSet<Assembly> activeModAssemblies = new HashSet<Assembly>();
        static int activeModAssembliesFrame = -1;

        static HashSet<Assembly> GetActiveModAssemblies()
        {
            int frame = Time.frameCount;
            if (activeModAssembliesFrame == frame)
                return activeModAssemblies;
            activeModAssembliesFrame = frame;
            activeModAssemblies.Clear();
#pragma warning disable 0612, 0618
            try
            {
                if (ModLoader.LoadedMods != null && ModLoader.ModScripts != null)
                {
                    for (int i = 0; i < ModLoader.LoadedMods.Count; i++)
                    {
                        var meta = ModLoader.LoadedMods[i];
                        if (meta == null || !meta.Active || meta.HasErrors)
                            continue;
                        if (ModLoader.ModScripts.TryGetValue(meta, out var script) &&
                            script?.LoadedAssembly != null)
                            activeModAssemblies.Add(script.LoadedAssembly);
                    }
                }
            }
            catch
            {
            }
#pragma warning restore 0612, 0618
            return activeModAssemblies;
        }

        static bool IsActiveModAssembly(Assembly asm) =>
            asm != null && GetActiveModAssemblies().Contains(asm);

        static Assembly[] AllowedTypeAssemblies()
        {
            if (buildAllowedAssemblies == null)
            {
                var list = new List<Assembly> { GameAssembly };
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm == GameAssembly)
                        continue;
                    string name = asm.GetName().Name;
                    if (name == "UnityEngine" || name.StartsWith("UnityEngine.", StringComparison.Ordinal))
                        list.Add(asm);
                }
                buildAllowedAssemblies = list.ToArray();
            }
            return buildAllowedAssemblies;
        }

        static bool IsAllowedGameOrUnityAssembly(Assembly asm)
        {
            if (asm == null)
                return false;
            if (asm == GameAssembly || IsActiveModAssembly(asm))
                return true;
            string name = asm.GetName().Name;
            return name == "UnityEngine" || name.StartsWith("UnityEngine.", StringComparison.Ordinal);
        }

        static bool IsAllowedMonoBehaviourType(Type t) =>
            t != null && (t.Assembly == GameAssembly || IsActiveModAssembly(t.Assembly)) &&
            typeof(MonoBehaviour).IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters;

        static Type ResolveMonoBehaviourType(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxBuildNameLength)
                throw new InvalidDataException("Invalid component type name");
            if (buildMonoCache.TryGetValue(name, out var cached) && IsAllowedMonoBehaviourType(cached))
                return cached;
            var t = GameAssembly.GetType(name, false);
            if (t == null)
            {
                foreach (var asm in GetActiveModAssemblies())
                {
                    t = asm.GetType(name, false);
                    if (t != null)
                        break;
                }
            }
            if (!IsAllowedMonoBehaviourType(t))
                throw new InvalidDataException("Disallowed component type: " + name);
            buildMonoCache[name] = t;
            return t;
        }

        static bool IsAllowedRefComponentType(Type t) =>
            t != null && typeof(Component).IsAssignableFrom(t) && !t.ContainsGenericParameters &&
            IsAllowedGameOrUnityAssembly(t.Assembly);

        static Type ResolveRefComponentType(string name)
        {
            if (name.Length == 0)
                return null;
            if (name.Length > MaxBuildNameLength)
                throw new InvalidDataException("Invalid reference component type name");
            if (buildRefCache.TryGetValue(name, out var cached) && IsAllowedRefComponentType(cached))
                return cached;
            foreach (var asm in AllowedTypeAssemblies())
            {
                var t = asm.GetType(name, false);
                if (IsAllowedRefComponentType(t))
                {
                    buildRefCache[name] = t;
                    return t;
                }
            }
            foreach (var asm in GetActiveModAssemblies())
            {
                var t = asm.GetType(name, false);
                if (IsAllowedRefComponentType(t))
                {
                    buildRefCache[name] = t;
                    return t;
                }
            }
            throw new InvalidDataException("Disallowed reference component type: " + name);
        }

        static bool IsAllowedEnumType(Type t) =>
            t != null && t.IsEnum && !t.ContainsGenericParameters && IsAllowedGameOrUnityAssembly(t.Assembly);

        static Type ResolveEnumType(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxBuildNameLength)
                throw new InvalidDataException("Invalid enum type name");
            if (buildEnumCache.TryGetValue(name, out var cached) && IsAllowedEnumType(cached))
                return cached;
            foreach (var asm in AllowedTypeAssemblies())
            {
                var t = asm.GetType(name, false);
                if (IsAllowedEnumType(t))
                {
                    buildEnumCache[name] = t;
                    return t;
                }
            }
            foreach (var asm in GetActiveModAssemblies())
            {
                var t = asm.GetType(name, false);
                if (IsAllowedEnumType(t))
                {
                    buildEnumCache[name] = t;
                    return t;
                }
            }
            throw new InvalidDataException("Disallowed enum type: " + name);
        }

        static long UnboxEnum(object value)
        {
            var code = Type.GetTypeCode(Enum.GetUnderlyingType(value.GetType()));
            return code == TypeCode.UInt64 ? unchecked((long)Convert.ToUInt64(value)) : Convert.ToInt64(value);
        }

        static object BoxEnum(Type enumType, long raw)
        {
            switch (Type.GetTypeCode(Enum.GetUnderlyingType(enumType)))
            {
            case TypeCode.SByte:
                return Enum.ToObject(enumType, unchecked((sbyte)raw));
            case TypeCode.Byte:
                return Enum.ToObject(enumType, unchecked((byte)raw));
            case TypeCode.Int16:
                return Enum.ToObject(enumType, unchecked((short)raw));
            case TypeCode.UInt16:
                return Enum.ToObject(enumType, unchecked((ushort)raw));
            case TypeCode.Int32:
                return Enum.ToObject(enumType, unchecked((int)raw));
            case TypeCode.UInt32:
                return Enum.ToObject(enumType, unchecked((uint)raw));
            case TypeCode.Int64:
                return Enum.ToObject(enumType, raw);
            case TypeCode.UInt64:
                return Enum.ToObject(enumType, unchecked((ulong)raw));
            default:
                throw new InvalidDataException("Unsupported enum underlying type");
            }
        }

        static void WriteBuildString(BinaryWriter w, string value, int maxChars)
        {
            if (value == null)
                value = "";
            if (value.Length > maxChars)
                throw new InvalidDataException("String exceeds length limit");
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            w.Write(bytes.Length);
            if (bytes.Length > 0)
                w.Write(bytes);
        }

        static string ReadBuildString(BinaryReader r, int maxChars)
        {
            int byteLen = r.ReadInt32();
            if (byteLen < 0 || byteLen > maxChars * 4 || byteLen > r.BaseStream.Length - r.BaseStream.Position)
                throw new InvalidDataException("Invalid string length");
            if (byteLen == 0)
                return "";
            byte[] bytes = r.ReadBytes(byteLen);
            if (bytes.Length != byteLen)
                throw new InvalidDataException("Truncated string");
            string s = Encoding.UTF8.GetString(bytes);
            if (s.Length > maxChars)
                throw new InvalidDataException("String exceeds character limit");
            return s;
        }

        static bool IsSafeFinite(float v) => Math.Abs(v) <= MaxBuildFiniteMagnitude;
        static bool IsSafeFinite(Vector2 v) => IsSafeFinite(v.x) && IsSafeFinite(v.y);
        static bool IsSafeFinite(Vector3 v) => IsSafeFinite(v.x) && IsSafeFinite(v.y) && IsSafeFinite(v.z);
        static bool IsSafeFinite(Vector4 v) =>
            IsSafeFinite(v.x) && IsSafeFinite(v.y) && IsSafeFinite(v.z) && IsSafeFinite(v.w);
        static bool IsSafeFinite(Color v) =>
            IsSafeFinite(v.r) && IsSafeFinite(v.g) && IsSafeFinite(v.b) && IsSafeFinite(v.a);
        static bool IsSafeFinite(Quaternion v) =>
            IsSafeFinite(v.x) && IsSafeFinite(v.y) && IsSafeFinite(v.z) && IsSafeFinite(v.w);
        static bool IsSafeFinite(Bounds v) => IsSafeFinite(v.center) && IsSafeFinite(v.size);
        static bool IsSafeFinite(Rect v) =>
            IsSafeFinite(v.x) && IsSafeFinite(v.y) && IsSafeFinite(v.width) && IsSafeFinite(v.height);

        static float ReadBuildFiniteFloat(BinaryReader r) => Number(r, MaxBuildFiniteMagnitude);

        static float ReadBuildScalarFloat(BinaryReader r)
        {
            float v = r.ReadSingle();
            if (float.IsNaN(v))
                throw new InvalidDataException("NaN float");
            return v;
        }

        static double ReadBuildScalarDouble(BinaryReader r)
        {
            double v = r.ReadDouble();
            if (double.IsNaN(v))
                throw new InvalidDataException("NaN double");
            return v;
        }

        static BuildValueTag ClassifyScalarType(Type t)
        {
            if (t == null)
                return BuildValueTag.Null;
            if (t == typeof(bool))
                return BuildValueTag.Bool;
            if (t == typeof(byte))
                return BuildValueTag.Byte;
            if (t == typeof(sbyte))
                return BuildValueTag.SByte;
            if (t == typeof(short))
                return BuildValueTag.Int16;
            if (t == typeof(ushort))
                return BuildValueTag.UInt16;
            if (t == typeof(int))
                return BuildValueTag.Int32;
            if (t == typeof(uint))
                return BuildValueTag.UInt32;
            if (t == typeof(long))
                return BuildValueTag.Int64;
            if (t == typeof(ulong))
                return BuildValueTag.UInt64;
            if (t == typeof(float))
                return BuildValueTag.Single;
            if (t == typeof(double))
                return BuildValueTag.Double;
            if (t == typeof(string))
                return BuildValueTag.String;
            if (t == typeof(Guid))
                return BuildValueTag.Guid;
            if (t == typeof(Vector2))
                return BuildValueTag.Vector2;
            if (t == typeof(Vector3))
                return BuildValueTag.Vector3;
            if (t == typeof(Vector4))
                return BuildValueTag.Vector4;
            if (t == typeof(Color))
                return BuildValueTag.Color;
            if (t == typeof(Color32))
                return BuildValueTag.Color32;
            if (t == typeof(Quaternion))
                return BuildValueTag.Quaternion;
            if (t == typeof(LayerMask))
                return BuildValueTag.LayerMask;
            if (t == typeof(OptionalInt))
                return BuildValueTag.OptionalInt;
            if (t == typeof(OptionalFloat))
                return BuildValueTag.OptionalFloat;
            if (t == typeof(Vector2Int))
                return BuildValueTag.Vector2Int;
            if (t == typeof(Vector3Int))
                return BuildValueTag.Vector3Int;
            if (t == typeof(Bounds))
                return BuildValueTag.Bounds;
            if (t == typeof(Rect))
                return BuildValueTag.Rect;
            if (IsAllowedEnumType(t))
                return BuildValueTag.Enum;
            if (Array.IndexOf(BuildStructs, t) >= 0)
                return BuildValueTag.Struct;
            return BuildValueTag.Null;
        }

        static bool CanWriteScalar(object value, BuildValueTag tag)
        {
            switch (tag)
            {
            case BuildValueTag.Bool:
            case BuildValueTag.Byte:
            case BuildValueTag.SByte:
            case BuildValueTag.Int16:
            case BuildValueTag.UInt16:
            case BuildValueTag.Int32:
            case BuildValueTag.UInt32:
            case BuildValueTag.Int64:
            case BuildValueTag.UInt64:
            case BuildValueTag.Guid:
            case BuildValueTag.Color32:
            case BuildValueTag.LayerMask:
            case BuildValueTag.OptionalInt:
            case BuildValueTag.Vector2Int:
            case BuildValueTag.Vector3Int:
            case BuildValueTag.Enum:
                return value != null;
            case BuildValueTag.Single:
                return value is float f && !float.IsNaN(f);
            case BuildValueTag.Double:
                return value is double d && !double.IsNaN(d);
            case BuildValueTag.String:
                return value == null || (value is string s && s.Length <= MaxBuildStringLength);
            case BuildValueTag.Vector2:
                return value is Vector2 v2 && IsSafeFinite(v2);
            case BuildValueTag.Vector3:
                return value is Vector3 v3 && IsSafeFinite(v3);
            case BuildValueTag.Vector4:
                return value is Vector4 v4 && IsSafeFinite(v4);
            case BuildValueTag.Color:
                return value is Color c && IsSafeFinite(c);
            case BuildValueTag.Quaternion:
                return value is Quaternion q && IsSafeFinite(q);
            case BuildValueTag.OptionalFloat:
                return value is OptionalFloat of && !float.IsNaN(of.Value);
            case BuildValueTag.Bounds:
                return value is Bounds b && IsSafeFinite(b);
            case BuildValueTag.Rect:
                return value is Rect rect && IsSafeFinite(rect);
            case BuildValueTag.Struct:
                foreach (var part in buildStructFields[Array.IndexOf(BuildStructs, value.GetType())])
                    if (!CanWriteScalar(part.GetValue(value), ClassifyScalarType(part.FieldType)))
                        return false;
                return true;
            default:
                return false;
            }
        }

        static bool CanWriteValue(object value)
        {
            if (value == null)
                return true;
            var t = value.GetType();
            if (t.IsArray)
            {
                var arr = (Array)value;
                if (arr.Rank != 1 || arr.Length > MaxBuildArrayLength)
                    return false;
                var elemTag = ClassifyScalarType(t.GetElementType());
                if (elemTag == BuildValueTag.Null)
                    return false;
                for (int i = 0; i < arr.Length; i++)
                    if (!CanWriteScalar(arr.GetValue(i), elemTag))
                        return false;
                return true;
            }
            var tag = ClassifyScalarType(t);
            return tag != BuildValueTag.Null && CanWriteScalar(value, tag);
        }

        static void WriteScalarBody(BinaryWriter w, object value, BuildValueTag tag)
        {
            switch (tag)
            {
            case BuildValueTag.Bool:
                w.Write((bool)value);
                break;
            case BuildValueTag.Byte:
                w.Write((byte)value);
                break;
            case BuildValueTag.SByte:
                w.Write((sbyte)value);
                break;
            case BuildValueTag.Int16:
                w.Write((short)value);
                break;
            case BuildValueTag.UInt16:
                w.Write((ushort)value);
                break;
            case BuildValueTag.Int32:
                w.Write((int)value);
                break;
            case BuildValueTag.UInt32:
                w.Write((uint)value);
                break;
            case BuildValueTag.Int64:
                w.Write((long)value);
                break;
            case BuildValueTag.UInt64:
                w.Write((ulong)value);
                break;
            case BuildValueTag.Single:
                w.Write((float)value);
                break;
            case BuildValueTag.Double:
                w.Write((double)value);
                break;
            case BuildValueTag.String:
                if (value == null)
                {
                    w.Write(false);
                }
                else
                {
                    w.Write(true);
                    WriteBuildString(w, (string)value, MaxBuildStringLength);
                }
                break;
            case BuildValueTag.Guid:
                w.Write(((Guid)value).ToByteArray());
                break;
            case BuildValueTag.Vector2:
            {
                var v = (Vector2)value;
                w.Write(v.x);
                w.Write(v.y);
                break;
            }
            case BuildValueTag.Vector3:
            {
                var v = (Vector3)value;
                w.Write(v.x);
                w.Write(v.y);
                w.Write(v.z);
                break;
            }
            case BuildValueTag.Vector4:
            {
                var v = (Vector4)value;
                w.Write(v.x);
                w.Write(v.y);
                w.Write(v.z);
                w.Write(v.w);
                break;
            }
            case BuildValueTag.Color:
            {
                var c = (Color)value;
                w.Write(c.r);
                w.Write(c.g);
                w.Write(c.b);
                w.Write(c.a);
                break;
            }
            case BuildValueTag.Color32:
            {
                var c = (Color32)value;
                w.Write(c.r);
                w.Write(c.g);
                w.Write(c.b);
                w.Write(c.a);
                break;
            }
            case BuildValueTag.Quaternion:
            {
                var q = (Quaternion)value;
                w.Write(q.x);
                w.Write(q.y);
                w.Write(q.z);
                w.Write(q.w);
                break;
            }
            case BuildValueTag.Enum:
                w.Write(UnboxEnum(value));
                break;
            case BuildValueTag.LayerMask:
                w.Write(((LayerMask)value).value);
                break;
            case BuildValueTag.OptionalInt:
            {
                var oi = (OptionalInt)value;
                w.Write(oi.Active);
                w.Write(oi.Value);
                break;
            }
            case BuildValueTag.OptionalFloat:
            {
                var of = (OptionalFloat)value;
                w.Write(of.Active);
                w.Write(of.Value);
                break;
            }
            case BuildValueTag.Vector2Int:
            {
                var v = (Vector2Int)value;
                w.Write(v.x);
                w.Write(v.y);
                break;
            }
            case BuildValueTag.Vector3Int:
            {
                var v = (Vector3Int)value;
                w.Write(v.x);
                w.Write(v.y);
                w.Write(v.z);
                break;
            }
            case BuildValueTag.Bounds:
            {
                var b = (Bounds)value;
                var c = b.center;
                var s = b.size;
                w.Write(c.x);
                w.Write(c.y);
                w.Write(c.z);
                w.Write(s.x);
                w.Write(s.y);
                w.Write(s.z);
                break;
            }
            case BuildValueTag.Rect:
            {
                var rect = (Rect)value;
                w.Write(rect.x);
                w.Write(rect.y);
                w.Write(rect.width);
                w.Write(rect.height);
                break;
            }
            case BuildValueTag.Struct:
            {
                int index = Array.IndexOf(BuildStructs, value.GetType());
                w.Write((byte)index);
                foreach (var f in buildStructFields[index])
                    WriteBuildScalar(w, f.GetValue(value), f.FieldType);
                break;
            }
            default:
                throw new InvalidDataException("Unsupported value tag");
            }
        }

        static object ReadScalarBody(BinaryReader r, BuildValueTag tag, Type enumType = null)
        {
            switch (tag)
            {
            case BuildValueTag.Bool:
                return r.ReadBoolean();
            case BuildValueTag.Byte:
                return r.ReadByte();
            case BuildValueTag.SByte:
                return r.ReadSByte();
            case BuildValueTag.Int16:
                return r.ReadInt16();
            case BuildValueTag.UInt16:
                return r.ReadUInt16();
            case BuildValueTag.Int32:
                return r.ReadInt32();
            case BuildValueTag.UInt32:
                return r.ReadUInt32();
            case BuildValueTag.Int64:
                return r.ReadInt64();
            case BuildValueTag.UInt64:
                return r.ReadUInt64();
            case BuildValueTag.Single:
                return ReadBuildScalarFloat(r);
            case BuildValueTag.Double:
                return ReadBuildScalarDouble(r);
            case BuildValueTag.String:
                return r.ReadBoolean() ? ReadBuildString(r, MaxBuildStringLength) : null;
            case BuildValueTag.Guid:
            {
                byte[] b = r.ReadBytes(16);
                if (b.Length != 16)
                    throw new InvalidDataException("Truncated guid");
                return new Guid(b);
            }
            case BuildValueTag.Vector2:
                return new Vector2(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r));
            case BuildValueTag.Vector3:
                return new Vector3(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r));
            case BuildValueTag.Vector4:
                return new Vector4(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r),
                                   ReadBuildFiniteFloat(r));
            case BuildValueTag.Color:
                return new Color(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r),
                                 ReadBuildFiniteFloat(r));
            case BuildValueTag.Color32:
                return new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
            case BuildValueTag.Quaternion:
                return new Quaternion(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r),
                                      ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r));
            case BuildValueTag.Enum:
                return BoxEnum(enumType, r.ReadInt64());
            case BuildValueTag.LayerMask:
                return new LayerMask { value = r.ReadInt32() };
            case BuildValueTag.OptionalInt:
                return new OptionalInt { Active = r.ReadBoolean(), Value = r.ReadInt32() };
            case BuildValueTag.OptionalFloat:
                return new OptionalFloat { Active = r.ReadBoolean(), Value = ReadBuildScalarFloat(r) };
            case BuildValueTag.Vector2Int:
                return new Vector2Int(r.ReadInt32(), r.ReadInt32());
            case BuildValueTag.Vector3Int:
                return new Vector3Int(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            case BuildValueTag.Bounds:
                return new Bounds(
                    new Vector3(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r)),
                    new Vector3(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r)));
            case BuildValueTag.Rect:
                return new Rect(ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r), ReadBuildFiniteFloat(r),
                                ReadBuildFiniteFloat(r));
            case BuildValueTag.Struct:
            {
                int index = r.ReadByte();
                if (index >= BuildStructs.Length || (enumType != null && enumType != BuildStructs[index]))
                    throw new InvalidDataException("Unsupported struct");
                object value = Activator.CreateInstance(BuildStructs[index]);
                foreach (var f in buildStructFields[index])
                {
                    object part = ReadBuildScalar(r);
                    if (part != null && part.GetType() != f.FieldType)
                        throw new InvalidDataException("Unexpected struct field type");
                    f.SetValue(value, part);
                }
                return value;
            }
            default:
                throw new InvalidDataException("Unsupported value tag");
            }
        }

        static Type ResolveBuildStruct(int index) =>
            index < BuildStructs.Length ? BuildStructs[index]
                                        : throw new InvalidDataException("Unsupported struct");

        static Type ElementTypeForTag(BuildValueTag tag)
        {
            switch (tag)
            {
            case BuildValueTag.Bool:
                return typeof(bool);
            case BuildValueTag.Byte:
                return typeof(byte);
            case BuildValueTag.SByte:
                return typeof(sbyte);
            case BuildValueTag.Int16:
                return typeof(short);
            case BuildValueTag.UInt16:
                return typeof(ushort);
            case BuildValueTag.Int32:
                return typeof(int);
            case BuildValueTag.UInt32:
                return typeof(uint);
            case BuildValueTag.Int64:
                return typeof(long);
            case BuildValueTag.UInt64:
                return typeof(ulong);
            case BuildValueTag.Single:
                return typeof(float);
            case BuildValueTag.Double:
                return typeof(double);
            case BuildValueTag.String:
                return typeof(string);
            case BuildValueTag.Guid:
                return typeof(Guid);
            case BuildValueTag.Vector2:
                return typeof(Vector2);
            case BuildValueTag.Vector3:
                return typeof(Vector3);
            case BuildValueTag.Vector4:
                return typeof(Vector4);
            case BuildValueTag.Color:
                return typeof(Color);
            case BuildValueTag.Color32:
                return typeof(Color32);
            case BuildValueTag.Quaternion:
                return typeof(Quaternion);
            case BuildValueTag.LayerMask:
                return typeof(LayerMask);
            case BuildValueTag.OptionalInt:
                return typeof(OptionalInt);
            case BuildValueTag.OptionalFloat:
                return typeof(OptionalFloat);
            case BuildValueTag.Vector2Int:
                return typeof(Vector2Int);
            case BuildValueTag.Vector3Int:
                return typeof(Vector3Int);
            case BuildValueTag.Bounds:
                return typeof(Bounds);
            case BuildValueTag.Rect:
                return typeof(Rect);
            default:
                throw new InvalidDataException("Unsupported array element tag");
            }
        }

        static void WriteBuildValue(BinaryWriter w, object value)
        {
            if (value == null)
            {
                w.Write((byte)BuildValueTag.Null);
                return;
            }
            var t = value.GetType();
            if (t.IsArray)
            {
                var arr = (Array)value;
                var elemType = t.GetElementType();
                var elemTag = ClassifyScalarType(elemType);
                w.Write((byte)BuildValueTag.Array);
                w.Write((byte)elemTag);
                if (elemTag == BuildValueTag.Enum)
                    WriteBuildString(w, elemType.FullName, MaxBuildNameLength);
                else if (elemTag == BuildValueTag.Struct)
                    w.Write((byte)Array.IndexOf(BuildStructs, elemType));
                w.Write(arr.Length);
                for (int i = 0; i < arr.Length; i++)
                    WriteScalarBody(w, arr.GetValue(i), elemTag);
                return;
            }
            WriteBuildScalar(w, value, t);
        }
        static void WriteBuildScalar(BinaryWriter w, object value, Type t)
        {
            var tag = ClassifyScalarType(t);
            w.Write((byte)tag);
            if (tag == BuildValueTag.Enum)
                WriteBuildString(w, t.FullName, MaxBuildNameLength);
            WriteScalarBody(w, value, tag);
        }
        static object ReadBuildScalar(BinaryReader r)
        {
            var tag = (BuildValueTag)r.ReadByte();
            return ReadScalarBody(
                r, tag, tag == BuildValueTag.Enum ? ResolveEnumType(ReadBuildString(r, MaxBuildNameLength)) : null);
        }

        static object ReadBuildValue(BinaryReader r)
        {
            var tag = (BuildValueTag)r.ReadByte();
            if (tag == BuildValueTag.Null)
                return null;
            if (tag == BuildValueTag.Array)
            {
                var elemTag = (BuildValueTag)r.ReadByte();
                if (elemTag == BuildValueTag.Null || elemTag == BuildValueTag.Array)
                    throw new InvalidDataException("Invalid array element tag");
                Type elemType = elemTag == BuildValueTag.Enum
                                    ? ResolveEnumType(ReadBuildString(r, MaxBuildNameLength))
                                : elemTag == BuildValueTag.Struct ? ResolveBuildStruct(r.ReadByte())
                                                                  : ElementTypeForTag(elemTag);
                int len = r.ReadInt32();
                if (len < 0 || len > MaxBuildArrayLength)
                    throw new InvalidDataException("Array length out of bounds");
                var arr = Array.CreateInstance(elemType, len);
                for (int i = 0; i < len; i++)
                    arr.SetValue(ReadScalarBody(r, elemTag, elemType), i);
                return arr;
            }
            Type enumType =
                tag == BuildValueTag.Enum ? ResolveEnumType(ReadBuildString(r, MaxBuildNameLength)) : null;
            return ReadScalarBody(r, tag, enumType);
        }

        static void WriteTransform(BinaryWriter w, TransformPrototype t)
        {
            Point(w, t.RelativePosition);
            w.Write(t.RelativeRotation);
            w.Write(t.LocalScale.x);
            w.Write(t.LocalScale.y);
            w.Write(t.LocalScale.z);
        }

        static TransformPrototype ReadTransform(BinaryReader r)
        {
            var pos = Point(r);
            float rot = Number(r);
            float sx = Number(r, 100), sy = Number(r, 100), sz = Number(r, 100);
            return new TransformPrototype(pos, rot, new Vector3(sx, sy, sz));
        }

        static void WriteValueMap(BinaryWriter w, Dictionary<string, object> map, ref int skippedFields)
        {
            if (map == null || map.Count == 0)
            {
                w.Write(0);
                return;
            }
            var entries = new List<KeyValuePair<string, object>>(map.Count);
            foreach (var pair in map)
            {
                if (entries.Count >= MaxBuildMembersPerComponent || string.IsNullOrEmpty(pair.Key) ||
                    pair.Key.Length > MaxBuildNameLength || !CanWriteValue(pair.Value))
                {
                    skippedFields++;
                    continue;
                }
                entries.Add(pair);
            }
            w.Write(entries.Count);
            foreach (var pair in entries)
            {
                WriteBuildString(w, pair.Key, MaxBuildNameLength);
                WriteBuildValue(w, pair.Value);
            }
        }

        static Dictionary<string, object> ReadValueMap(BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxBuildMembersPerComponent)
                throw new InvalidDataException("Member count out of bounds");
            var map = new Dictionary<string, object>(count);
            for (int i = 0; i < count; i++)
            {
                string key = ReadBuildString(r, MaxBuildNameLength);
                if (key.Length == 0 || map.ContainsKey(key))
                    throw new InvalidDataException("Invalid or duplicate member key");
                map.Add(key, ReadBuildValue(r));
            }
            return map;
        }

        static void WriteReferenceMap(
            BinaryWriter w, Dictionary<string, MonoBehaviourPrototype.ComponentReferenceLink> map,
            ref int skippedFields)
        {
            if (map == null || map.Count == 0)
            {
                w.Write(0);
                return;
            }
            var entries =
                new List<KeyValuePair<string, MonoBehaviourPrototype.ComponentReferenceLink>>(map.Count);
            foreach (var pair in map)
            {
                var link = pair.Value;
                if (entries.Count >= MaxBuildMembersPerComponent || string.IsNullOrEmpty(pair.Key) ||
                    pair.Key.Length > MaxBuildNameLength ||
                    (link.ComponentType != null && !IsAllowedRefComponentType(link.ComponentType)))
                {
                    skippedFields++;
                    continue;
                }
                entries.Add(pair);
            }
            w.Write(entries.Count);
            foreach (var pair in entries)
            {
                WriteBuildString(w, pair.Key, MaxBuildNameLength);
                w.Write(pair.Value.UniqueIdentity.ToByteArray());
                WriteBuildString(w, pair.Value.ComponentType != null ? pair.Value.ComponentType.FullName : "",
                                 MaxBuildNameLength);
            }
        }

        static Dictionary<string, MonoBehaviourPrototype.ComponentReferenceLink> ReadReferenceMap(
            BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxBuildMembersPerComponent)
                throw new InvalidDataException("Reference count out of bounds");
            var map = new Dictionary<string, MonoBehaviourPrototype.ComponentReferenceLink>(count);
            for (int i = 0; i < count; i++)
            {
                string key = ReadBuildString(r, MaxBuildNameLength);
                if (key.Length == 0 || map.ContainsKey(key))
                    throw new InvalidDataException("Invalid or duplicate reference key");
                byte[] guidBytes = r.ReadBytes(16);
                if (guidBytes.Length != 16)
                    throw new InvalidDataException("Truncated reference guid");
                string compTypeName = ReadBuildString(r, MaxBuildNameLength);
                Type compType = ResolveRefComponentType(compTypeName);
                map.Add(key, new MonoBehaviourPrototype.ComponentReferenceLink(new Guid(guidBytes), compType));
            }
            return map;
        }

        static void WriteComponents(BinaryWriter w, MonoBehaviourPrototype[] list, ref int totalComponents,
                                    ref int skippedComponents, ref int skippedFields)
        {
            if (list == null || list.Length == 0)
            {
                w.Write(0);
                return;
            }
            var valid = new List<MonoBehaviourPrototype>(list.Length);
            foreach (var proto in list)
            {
                if (proto == null)
                    continue;
                if (!IsAllowedMonoBehaviourType(proto.Type) || valid.Count >= MaxBuildComponentsPerNode ||
                    totalComponents >= MaxBuildTotalComponents)
                {
                    skippedComponents++;
                    continue;
                }
                valid.Add(proto);
                totalComponents++;
            }
            w.Write(valid.Count);
            foreach (var proto in valid)
            {
                WriteBuildString(w, proto.Type.FullName, MaxBuildNameLength);
                w.Write(proto.Enabled);
                WriteValueMap(w, proto.storedFields, ref skippedFields);
                WriteValueMap(w, proto.storedProperties, ref skippedFields);
                WriteReferenceMap(w, proto.storedReferenceFields, ref skippedFields);
            }
        }

        static MonoBehaviourPrototype[] ReadComponents(BinaryReader r, ref int totalComponents,
                                                       ref int wireCount, ref int linkCount, ref int pinCount,
                                                       ref int beltCount)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxBuildComponentsPerNode ||
                totalComponents + count > MaxBuildTotalComponents)
                throw new InvalidDataException("Component count out of bounds");
            totalComponents += count;
            if (count == 0)
                return Array.Empty<MonoBehaviourPrototype>();
            var list = new MonoBehaviourPrototype[count];
            for (int i = 0; i < count; i++)
            {
                Type t = ResolveMonoBehaviourType(ReadBuildString(r, MaxBuildNameLength));
                if (typeof(WireBehaviour).IsAssignableFrom(t))
                    wireCount++;
                else if (typeof(LinkDeviceBehaviour).IsAssignableFrom(t))
                    linkCount++;
                else if (typeof(PinBehaviour).IsAssignableFrom(t))
                    pinCount++;
                else if (typeof(SerpentineBeltBehaviour).IsAssignableFrom(t))
                    beltCount++;
                bool enabled = r.ReadBoolean();
                var fields = ReadValueMap(r);
                var props = ReadValueMap(r);
                var refs = ReadReferenceMap(r);
                list[i] = new MonoBehaviourPrototype { Type = t, Enabled = enabled, storedFields = fields,
                                                       storedProperties = props,
                                                       storedReferenceFields = refs };
            }
            return list;
        }

        static byte[] SerializeObjectStates(ObjectState[] states)
        {
            int totalChildren = 0, totalComponents = 0, skippedComponents = 0, skippedFields = 0;
            byte[] body;
            using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
            {
                w.Write(states.Length);
                foreach (var state in states)
                {
                    if (state == null || string.IsNullOrEmpty(state.SpawnableAssetName) ||
                        state.SpawnableAssetName.Length > 160)
                        throw new InvalidDataException("Invalid object state asset name");
                    WriteBuildString(w, state.SpawnableAssetName, 160);
                    WriteTransform(w, state.Root);
                    var children = state.Children;
                    int childCount = children != null ? children.Count : 0;
                    if (childCount > MaxBuildChildrenPerRoot ||
                        totalChildren + childCount > MaxBuildTotalChildren)
                        throw new InvalidDataException("Too many child transforms");
                    totalChildren += childCount;
                    w.Write(childCount);
                    if (children != null)
                        foreach (var pair in children)
                        {
                            WriteBuildString(w, pair.Key, MaxBuildNameLength);
                            WriteTransform(w, pair.Value);
                        }
                    WriteComponents(w, state.RootComponentData, ref totalComponents, ref skippedComponents,
                                    ref skippedFields);
                    var childData = state.ChildComponentData;
                    int childDataCount = childData != null ? childData.Count : 0;
                    if (childDataCount > MaxBuildChildrenPerRoot)
                        throw new InvalidDataException("Too many child component entries");
                    w.Write(childDataCount);
                    if (childData != null)
                        foreach (var pair in childData)
                        {
                            WriteBuildString(w, pair.Key, MaxBuildNameLength);
                            WriteComponents(w, pair.Value, ref totalComponents, ref skippedComponents,
                                            ref skippedFields);
                        }
                }
                body = ms.ToArray();
            }
            using (var outMs = new MemoryStream())
            {
                using (var deflate = new DeflateStream(outMs, System.IO.Compression.CompressionLevel.Optimal, true))
                using (var header = new BinaryWriter(deflate, Encoding.UTF8, true))
                {
                    header.Write(BuildFormatVersion);
                    header.Write(skippedComponents);
                    header.Write(skippedFields);
                    header.Write(body);
                }
                return outMs.ToArray();
            }
        }

        static byte[] DecompressBuild(byte[] compressed)
        {
            using (var input = new MemoryStream(compressed, false))
            using (var deflate = new DeflateStream(input, CompressionMode.Decompress, false))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int total = 0, read;
                while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxBuildDecompressedBytes)
                        throw new InvalidDataException("Build exceeds decompressed size limit");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
        }

        static ObjectState[] ReadObjectStates(BinaryReader r, int expectedRoots, out int skippedComponents,
                                              out int skippedFields, out int wireCount, out int linkCount,
                                              out int pinCount, out int beltCount)
        {
            byte version = r.ReadByte();
            if (version != BuildFormatVersion)
                throw new InvalidDataException("Unsupported build format version");
            skippedComponents = r.ReadInt32();
            skippedFields = r.ReadInt32();
            if (skippedComponents < 0 || skippedFields < 0)
                throw new InvalidDataException("Invalid skip counts");
            int roots = r.ReadInt32();
            if (roots != expectedRoots || roots < 1 || roots > MaxBuildRoots)
                throw new InvalidDataException("Root count mismatch");
            var states = new ObjectState[roots];
            int totalChildren = 0, totalComponents = 0;
            wireCount = linkCount = pinCount = beltCount = 0;
            for (int i = 0; i < roots; i++)
            {
                string assetName = ReadBuildString(r, 160);
                if (assetName.Length == 0)
                    throw new InvalidDataException("Empty asset name");
                var rootPose = ReadTransform(r);
                int childCount = r.ReadInt32();
                if (childCount < 0 || childCount > MaxBuildChildrenPerRoot ||
                    totalChildren + childCount > MaxBuildTotalChildren)
                    throw new InvalidDataException("Child transform count out of bounds");
                totalChildren += childCount;
                var children = new Dictionary<string, TransformPrototype>(childCount);
                for (int c = 0; c < childCount; c++)
                {
                    string key = ReadBuildString(r, MaxBuildNameLength);
                    if (key.Length == 0 || children.ContainsKey(key))
                        throw new InvalidDataException("Invalid or duplicate child transform key");
                    children.Add(key, ReadTransform(r));
                }
                var rootComponents = ReadComponents(r, ref totalComponents, ref wireCount, ref linkCount,
                                                    ref pinCount, ref beltCount);
                int childDataCount = r.ReadInt32();
                if (childDataCount < 0 || childDataCount > MaxBuildChildrenPerRoot)
                    throw new InvalidDataException("Child component entry count out of bounds");
                var childData = new Dictionary<string, MonoBehaviourPrototype[]>(childDataCount);
                for (int c = 0; c < childDataCount; c++)
                {
                    string key = ReadBuildString(r, MaxBuildNameLength);
                    if (key.Length == 0 || childData.ContainsKey(key))
                        throw new InvalidDataException("Invalid or duplicate child component key");
                    childData.Add(key, ReadComponents(r, ref totalComponents, ref wireCount, ref linkCount,
                                                      ref pinCount, ref beltCount));
                }
                states[i] = new ObjectState(assetName, rootPose, children) { RootComponentData =
                                                                                 rootComponents,
                                                                             ChildComponentData = childData };
            }
            return states;
        }

        static string FileId(ContraptionMetaData meta)
        {
            if (meta == null || !File.Exists(meta.PathToDataFile))
                return "";
            using (var file = File.OpenRead(meta.PathToDataFile)) using (
                var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(file));
        }

        static void WriteBuild(BinaryWriter w, Contraption build, Vector2 point, bool flipped)
        {
            if (build?.ObjectStates == null || build.ObjectStates.Length < 1 ||
                build.ObjectStates.Length > MaxBuildRoots)
                throw new InvalidDataException("Choose a build with 1 to " + MaxBuildRoots + " objects");
            byte[] compressed = SerializeObjectStates(build.ObjectStates);
            var meta = CatalogBehaviour.Main.SelectedContraptionMetaData;
            string hash = FileId(meta);
            string name = meta?.Name ?? "";
            if (name.Length > 180)
                name = name.Substring(0, 180);
            WriteBuildString(w, hash, 64);
            WriteBuildString(w, name, 180);
            Point(w, point);
            w.Write(flipped);
            w.Write(build.ObjectStates.Length);
            w.Write(compressed.Length);
            w.Write(compressed);
        }

        static bool InterceptPaste(Contraption __0, bool __1)
        {
            if (!Main || !Main.Guest)
                return true;
            if (!Main.started)
                return false;
            if (!Main.HasPerm(HostPerms.AllowContraptions))
            {
                Notify("Host disabled Contraptions");
                return false;
            }
            try
            {
                byte[] body;
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    WriteBuild(w, __0, Global.main.MousePosition, __1);
                    body = stream.ToArray();
                }
                if (body.Length > MaxBuildPacketBytes)
                    throw new InvalidDataException("Build exceeds size limit");
                if (1 + body.Length <= SinglePasteMaxBytes)
                {
                    var frame = new byte[1 + body.Length];
                    frame[0] = Paste;
                    Buffer.BlockCopy(body, 0, frame, 1, body.Length);
                    Main.link.Send(frame);
                }
                else
                {
                    uint transferId = ++pasteTransferSerial;
                    int chunkCount = (body.Length + PasteChunkSize - 1) / PasteChunkSize;
                    if (chunkCount > MaxPasteChunks)
                        throw new InvalidDataException("Build exceeds chunk limit");
                    for (int i = 0; i < chunkCount; i++)
                    {
                        int offset = i * PasteChunkSize;
                        int len = Math.Min(PasteChunkSize, body.Length - offset);
                        using (var cs = new MemoryStream(15 + len)) using (var cw = new BinaryWriter(cs))
                        {
                            cw.Write(PasteChunk);
                            cw.Write(transferId);
                            cw.Write((ushort)i);
                            cw.Write((ushort)chunkCount);
                            cw.Write(body.Length);
                            cw.Write(len);
                            cw.Write(body, offset, len);
                            Main.link.Send(cs.ToArray(), false);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Main.Logger.LogWarning(e);
                NotificationControllerBehaviour.Show(
                    "Cannot send this build. Check the object and size limits.");
            }
            return false;
        }

        static bool CanPasteBuildAsset(string assetName, out SpawnableAsset asset)
        {
            asset = null;
            if (string.IsNullOrEmpty(assetName))
                return false;
            asset = LookupSpawnable(assetName, true);
            // ObjectState.CreateNew instantiates spawnableAsset.Prefab directly.
            return asset != null && asset.Prefab != null;
        }

        static Contraption MatchingBuild(string hash, string name)
        {
            if (hash.Length != 44 || name.Length > 180)
                return null;
            var cat = CatalogBehaviour.Main;
            if (cat.SelectedContraption != null && hash == FileId(cat.SelectedContraptionMetaData))
                return cat.SelectedContraption;
            foreach (var meta in ContraptionSerialiser.GetAllContraptions()
                         .Where(m => m != null && m.Name == name)
                         .Take(8))
            {
                if (hash == FileId(meta))
                    return ContraptionSerialiser.LoadContraption(meta);
            }
            return null;
        }

        void TellPeer(int peerId, string text)
        {
            if (!Host || link == null || peerId <= 0)
            {
                Tell(text);
                return;
            }
            if (string.IsNullOrEmpty(text))
                return;
            if (text.Length > 120)
                text = text.Substring(0, 120);
            try
            {
                using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
                {
                    w.Write(Notice);
                    w.Write(text);
                    link.SendTo(peerId, ms.ToArray(), false);
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink TellPeer failed: " + e.Message);
            }
        }

        internal void ReadPasteChunk(int peerId, BinaryReader r)
        {
            if (!Host)
                return;
            uint transferId = r.ReadUInt32();
            int chunkIndex = r.ReadUInt16();
            int chunkCount = r.ReadUInt16();
            int totalLen = r.ReadInt32();
            int chunkLen = r.ReadInt32();
            if (!HasPerm(HostPerms.AllowContraptions))
            {
                if (chunkIndex == 0)
                    DenyGuest(peerId, "Contraptions");
                return;
            }
            if (chunkCount < 1 || chunkCount > MaxPasteChunks || chunkIndex >= chunkCount ||
                totalLen < 1 || totalLen > MaxBuildPacketBytes ||
                chunkLen < 1 || chunkLen > PasteChunkSize ||
                chunkLen > r.BaseStream.Length - r.BaseStream.Position)
            {
                Logger.LogWarning("PlayLink rejected invalid PasteChunk from peer " + peerId);
                return;
            }
            byte[] data = r.ReadBytes(chunkLen);
            if (data.Length != chunkLen)
                return;
            var peer = GetPeer(peerId);
            float now = Time.unscaledTime;
            if (peer.pasteTransfers.Count > 0)
            {
                List<uint> expired = null;
                foreach (var kv in peer.pasteTransfers)
                    if (now - kv.Value.startedAt > 15f)
                        (expired ?? (expired = new List<uint>())).Add(kv.Key);
                if (expired != null)
                    for (int i = 0; i < expired.Count; i++)
                        peer.pasteTransfers.Remove(expired[i]);
            }
            if (!peer.pasteTransfers.TryGetValue(transferId, out var tr))
            {
                if (peer.pasteTransfers.Count >= 2)
                {
                    TellPeer(peerId, "Too many simultaneous build transfers");
                    return;
                }
                tr = new PasteTransfer
                {
                    totalLen = totalLen,
                    chunkCount = chunkCount,
                    chunks = new byte[chunkCount][],
                    startedAt = now
                };
                peer.pasteTransfers[transferId] = tr;
            }
            else if (tr.totalLen != totalLen || tr.chunkCount != chunkCount)
            {
                peer.pasteTransfers.Remove(transferId);
                return;
            }
            if (tr.chunks[chunkIndex] == null)
            {
                tr.chunks[chunkIndex] = data;
                tr.received++;
            }
            if (tr.received < tr.chunkCount)
                return;
            peer.pasteTransfers.Remove(transferId);
            var full = new byte[tr.totalLen];
            int pos = 0;
            for (int i = 0; i < tr.chunkCount; i++)
            {
                var part = tr.chunks[i];
                if (part == null || pos + part.Length > full.Length)
                    return;
                Buffer.BlockCopy(part, 0, full, pos, part.Length);
                pos += part.Length;
            }
            if (pos != full.Length)
                return;
            using (var ms = new MemoryStream(full, false)) using (var br = new BinaryReader(ms))
                PasteSelected(peerId, br);
        }

        internal void PasteSelected(BinaryReader r)
        {
            PasteSelected(-1, r);
        }

        internal void PasteSelected(int peerId, BinaryReader r)
        {
            if (Host && !HasPerm(HostPerms.AllowContraptions))
            {
                DenyGuest(peerId, "Contraptions");
                return;
            }
            try
            {
                string hash = ReadBuildString(r, 64), name = ReadBuildString(r, 180);
                var origin = Point(r);
                bool flip = r.ReadBoolean();
                int roots = r.ReadInt32();
                if (roots < 1 || roots > MaxBuildRoots)
                    throw new InvalidDataException("Invalid root count");
                int compressedLen = r.ReadInt32();
                if (compressedLen < 1 || compressedLen > MaxBuildPacketBytes ||
                    compressedLen > r.BaseStream.Length - r.BaseStream.Position)
                    throw new InvalidDataException("Invalid build payload length");
                byte[] compressed = r.ReadBytes(compressedLen);
                if (compressed.Length != compressedLen)
                    throw new InvalidDataException("Truncated build payload");
                if (roots + items.Count > MaxBuildRoots)
                {
                    TellPeer(peerId, "Build exceeds world limits");
                    return;
                }
                Contraption local = null;
                try
                {
                    local = MatchingBuild(hash, name);
                }
                catch (Exception e)
                {
                    Logger.LogWarning(e.Message);
                }
                if (local?.ObjectStates != null && local.ObjectStates.Length == roots)
                {
                    bool allValid = true;
                    bool hasExplosive = false;
                    for (int i = 0; i < local.ObjectStates.Length; i++)
                    {
                        var st = local.ObjectStates[i];
                        if (st == null || !CanPasteBuildAsset(st.SpawnableAssetName, out var localAsset))
                        {
                            allValid = false;
                            break;
                        }
                        if (!HasPerm(HostPerms.AllowExplosives) && IsExplosiveAsset(localAsset))
                            hasExplosive = true;
                    }
                    if (allValid)
                    {
                        if (hasExplosive)
                        {
                            DenyGuest(peerId, "Explosives");
                            return;
                        }
                        Remember(ObjectStateConverter.Convert(local.ObjectStates, origin, flip));
                        refresh = 0;
                        TellPeer(peerId, "Placed matching local build");
                        return;
                    }
                }
                byte[] raw = DecompressBuild(compressed);
                ObjectState[] states;
                int skippedComponents, skippedFields, wireCount, linkCount, pinCount, beltCount;
                using (var ms = new MemoryStream(raw, false)) using (var br = new BinaryReader(ms))
                {
                    states = ReadObjectStates(br, roots, out skippedComponents, out skippedFields,
                                              out wireCount, out linkCount, out pinCount, out beltCount);
                    if (ms.Position != ms.Length)
                        throw new InvalidDataException("Trailing data in build payload");
                }
                refresh = 0;
                CollectWires();
                if (wireCount > MaxWorldWires || wireCount + wires.Count > MaxWorldWires ||
                    linkCount > MaxWorldLinks || linkCount + deviceLinks.Count > MaxWorldLinks ||
                    pinCount > MaxWorldPins || pinCount + pins.Count > MaxWorldPins ||
                    beltCount > MaxWorldBelts || beltCount + belts.Count > MaxWorldBelts)
                {
                    TellPeer(peerId, "Build exceeds world limits");
                    return;
                }
                foreach (var state in states)
                {
                    if (!CanPasteBuildAsset(state.SpawnableAssetName, out var asset))
                    {
                        TellPeer(peerId,
                                 asset != null ? "Build item requires a prefab override"
                                               : "Build contains an unavailable or missing mod item");
                        return;
                    }
                    if (!HasPerm(HostPerms.AllowExplosives) && IsExplosiveAsset(asset))
                    {
                        DenyGuest(peerId, "Explosives");
                        return;
                    }
                }
                Remember(ObjectStateConverter.Convert(states, origin, flip));
                refresh = 0;
                TellPeer(peerId, "Placed " + roots + " parts" +
                                     (skippedComponents > 0
                                          ? " (skipped " + skippedComponents + " unsupported components)"
                                          : ""));
            }
            catch (Exception e)
            {
                Logger.LogWarning(e);
                TellPeer(peerId, "Unable to place this build");
            }
        }
    }
}
