using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Recognises the server's own subtitle code. <see cref="BuiltInRules"/> copies private rules of Jellyfin's
/// <c>SubtitleEncoder</c>, so FastSub may only work next to code it has rules for. That is decided by the code itself and
/// not by the server's version: most releases do not touch this code, and FastSub then keeps working by itself.
/// </summary>
/// <remarks>
/// <para>
/// The fingerprint is a hash of the compiled methods in <see cref="Covered"/>, written out as text in a form that
/// depends on the source and not on the build: a reference to a method, field, type or string is written as the name or
/// text it stands for, never as its number in the file; assembly names are left out; the number the compiler gives a
/// method inside the names of its lambdas and state machines is removed; short and long forms of an instruction are the
/// same; <c>nop</c> is skipped. The same source built by a different compiler can still give another fingerprint. FastSub
/// is then inactive, as with any code it does not know.
/// </para>
/// <para>
/// The assembly file is only read, with the metadata reader of the .NET runtime. No type of the server is loaded and none
/// of its code runs, so nothing here can change how the server starts.
/// </para>
/// </remarks>
internal static class ServerCode
{
    private const string Encoder = ShellLimits.BuiltInEncoderTypeName;
    private const string MediaEncoder = "MediaBrowser.MediaEncoding.Encoder.MediaEncoder";
    private const string EncodingUtils = "MediaBrowser.MediaEncoding.Encoder.EncodingUtils";

    /// <summary>
    /// The methods the fingerprint covers, all of them in the assembly of the encoder. Each stands for all its overloads
    /// and for the lambdas, local functions and state machines the compiler made from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not covered, because no change there can make a wrong subtitle out of what FastSub writes:
    /// how a request reaches <c>GetReadableFile</c> and what happens to the subtitle after it (<c>GetSubtitles</c>,
    /// <c>GetSubtitleStream</c>, <c>GetSubtitleFilePath</c>, the character set, conversion to other formats);
    /// external subtitle files (<c>NormalizeCodecToParserExtension</c>, <c>ConvertTextSubtitleToSrt</c>,
    /// <c>ExtractTextSubtitle</c> and what they call, <c>ExtractAllExtractableSubtitlesMKS</c>) and the font change in ASS
    /// files (<c>SetAssFont</c>), because FastSub leaves both to the server; disc images (<c>GetPrimaryPlaylistVobFiles</c>, <c>GetPrimaryPlaylistM2tsFiles</c>),
    /// for the same reason.
    /// </para>
    /// <para>
    /// Two rules FastSub copies lie there, both in <c>MediaSourceManager</c>, which is in another assembly: by which path
    /// <c>GetSubtitles</c> knows a video that is a symbolic link (<c>ResolveSymlinkPaths</c>,
    /// <see cref="BuiltInRules.ResolveSymlink"/>), and when the server reads the streams of a video again before it looks into
    /// the cache (<c>GetPlaybackMediaSources</c>, <see cref="SourceResolver.IsProbePending"/>). With the second rule set the
    /// sidecar names the path and the stream. If the server changes one of the two, it does not accept a file FastSub made for
    /// the wrong one, and if that happens again and again, <see cref="Preparer"/> leaves the video to the server. The sidecar
    /// of the first rule set names neither, so both have to be compared before a fingerprint is added for it.
    /// </para>
    /// <para>
    /// Not covered either: public members of the server that FastSub calls itself (<c>MediaStream</c>,
    /// <c>EncodingHelper.GetSubtitleStreamIndexForFfmpeg</c>, <c>IPathManager</c>, <c>IFileSystem</c>). If the server
    /// changes one of them, FastSub follows without knowing. If the server calls another one instead, the covered method
    /// that calls it changes.
    /// </para>
    /// </remarks>
    internal static readonly (string Type, string Method)[] Covered =
    {
        // Which requests extract, which streams, and which of them are left out because their cache file is fresh.
        (Encoder, "GetReadableFile"),
        (Encoder, "ExtractAllExtractableSubtitles"),

        // What an extraction does: the command line of ffmpeg, what happens to its output, and when a sidecar is written.
        (Encoder, "ExtractAllExtractableSubtitlesInternal"),
        (Encoder, "ExtractSubtitlesForFile"),
        (Encoder, "RunSubtitleExtractionProcess"),
        (MediaEncoder, "GetInputPathArgument"),
        (MediaEncoder, "GetInputArgument"),
        (EncodingUtils, "GetInputArgument"),
        (EncodingUtils, "GetConcatInputArgument"),
        (EncodingUtils, "GetFileInputArgument"),

        // The format and the name of a cache file, and whether ffmpeg copies the stream or converts it.
        (Encoder, "GetExtractableSubtitleFormat"),
        (Encoder, "GetExtractableSubtitleFileExtension"),
        (Encoder, "IsCodecCopyable"),
        (Encoder, "GetSubtitleCachePath"),

        // The sidecar, and when a cache file counts as fresh.
        (Encoder, "GetCacheMetaPath"),
        (Encoder, "FormatCacheMeta"),
        (Encoder, "IsCachedSubtitleFresh"),
        (Encoder, "WriteCacheMeta"),
    };

    /// <summary>
    /// The fingerprint of the server code an encoder type belongs to. Throws if it cannot be computed; the caller treats
    /// that like an unknown fingerprint.
    /// </summary>
    internal static string Fingerprint(Type encoderType)
    {
        using PEReader image = Open(encoderType.Module);
        return Hash(Describe(image));
    }

    /// <summary>
    /// The file a module was loaded from, read into memory. Throws if there is none, or if it is not the code that is running
    /// but one that was put there since the server started.
    /// </summary>
    internal static PEReader Open(Module module)
    {
        string file = module.Assembly.Location;
        if (string.IsNullOrEmpty(file))
        {
            throw new FileNotFoundException("the assembly has no file");
        }

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var image = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        try
        {
            MetadataReader metadata = image.GetMetadataReader();
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != module.ModuleVersionId)
            {
                throw new InvalidDataException("the file is not the loaded assembly");
            }

            return image;
        }
        catch (Exception)
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>The first 128 bits of the SHA-256 of the text, in hexadecimal: enough to tell two texts apart, short enough for a log line.</summary>
    internal static string Hash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    /// <summary>The covered methods as text. Throws if one of them, or anything they refer to, cannot be read.</summary>
    internal static string Describe(PEReader image)
    {
        var writer = new CodeWriter(image);
        foreach ((string type, string method) in Covered)
        {
            writer.Write(type, method);
        }

        return writer.ToString();
    }

    /// <summary>
    /// The method a compiler-generated name was made from: <c>M</c> for <c>&lt;M&gt;d__7</c>, <c>&lt;M&gt;b__7_0</c> or
    /// <c>&lt;&lt;M&gt;b__7_0&gt;d</c>. Null for any other name.
    /// </summary>
    internal static string? OriginOf(string name)
    {
        int start = 0;
        while (start < name.Length && name[start] == '<')
        {
            start++;
        }

        int end = start == 0 ? -1 : name.IndexOf('>', start);
        return end > start ? name[start..end] : null;
    }

    /// <summary>
    /// Removes the numbers that say where in its type or file a method stands, which change when a method is added
    /// elsewhere: <c>&lt;M&gt;d__7</c>, the first number of <c>&lt;M&gt;b__7_0</c>, <c>&lt;&gt;9__7_0</c>,
    /// <c>&lt;&gt;c__DisplayClass7_0</c> and <c>&lt;M&gt;g__F|7_0</c>, and the number in <c>&lt;3&gt;__M</c>. Numbers that
    /// count within the method stay.
    /// </summary>
    internal static string Normalise(string name)
    {
        if (!name.Contains('<', StringComparison.Ordinal))
        {
            return name;
        }

        var result = new StringBuilder(name.Length);
        int i = 0;
        while (i < name.Length)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                result.Append(name[i++]);
                continue;
            }

            int end = i;
            while (end < name.Length && char.IsAsciiDigit(name[end]))
            {
                end++;
            }

            ReadOnlySpan<char> before = name.AsSpan(0, i);
            bool numberFollows = end + 1 < name.Length && name[end] == '_' && char.IsAsciiDigit(name[end + 1]);
            bool position = before.EndsWith(">d__", StringComparison.Ordinal)
                || (numberFollows && (before.EndsWith("__", StringComparison.Ordinal) || before.EndsWith("DisplayClass", StringComparison.Ordinal) || before.EndsWith("|", StringComparison.Ordinal)))
                || (i == 1 && end < name.Length && name[end] == '>');
            if (!position)
            {
                result.Append(name, i, end - i);
            }

            i = end;
        }

        return result.ToString();
    }

    /// <summary>Writes methods as text.</summary>
    private sealed class CodeWriter
    {
        private static readonly Dictionary<int, OpCode> s_opCodes = ReadOpCodes();

        private readonly PEReader _image;
        private readonly MetadataReader _metadata;
        private readonly NameProvider _names;
        private readonly StringBuilder _text = new StringBuilder(64 * 1024);

        public CodeWriter(PEReader image)
        {
            _image = image;
            _metadata = image.GetMetadataReader();
            _names = new NameProvider();
        }

        public override string ToString() => _text.ToString();

        public void Write(string typeName, string methodName)
        {
            TypeDefinitionHandle type = FindType(typeName);
            var bodies = new List<MethodDefinitionHandle>();
            Collect(type, methodName, bodies, 0);
            _text.Append("== ").Append(typeName).Append("::").Append(methodName).Append('\n');
            if (bodies.Count == 0)
            {
                throw new MissingMethodException(typeName, methodName);
            }

            foreach (MethodDefinitionHandle body in bodies)
            {
                WriteMethod(body);
            }
        }

        // All opcodes by value, from the runtime's own list. Two-byte opcodes have 0xFE in the high byte.
        private static Dictionary<int, OpCode> ReadOpCodes()
        {
            var result = new Dictionary<int, OpCode>();
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.GetValue(null) is OpCode code)
                {
                    result[(ushort)code.Value] = code;
                }
            }

            return result;
        }

        private TypeDefinitionHandle FindType(string fullName)
        {
            foreach (TypeDefinitionHandle handle in _metadata.TypeDefinitions)
            {
                TypeDefinition type = _metadata.GetTypeDefinition(handle);
                if (!type.IsNested && string.Equals(NameProvider.Qualified(_metadata, type.Namespace, type.Name), fullName, StringComparison.Ordinal))
                {
                    return handle;
                }
            }

            throw new TypeLoadException("no type " + fullName);
        }

        // The overloads of the method in the type, and everything the compiler made from it, in the order of the file.
        private void Collect(TypeDefinitionHandle handle, string methodName, List<MethodDefinitionHandle> bodies, int depth)
        {
            NameProvider.CheckDepth(depth);
            TypeDefinition type = _metadata.GetTypeDefinition(handle);
            foreach (MethodDefinitionHandle method in type.GetMethods())
            {
                string name = _metadata.GetString(_metadata.GetMethodDefinition(method).Name);
                if (string.Equals(name, methodName, StringComparison.Ordinal) || string.Equals(OriginOf(name), methodName, StringComparison.Ordinal))
                {
                    bodies.Add(method);
                }
            }

            foreach (TypeDefinitionHandle nested in type.GetNestedTypes())
            {
                string name = _metadata.GetString(_metadata.GetTypeDefinition(nested).Name);
                if (string.Equals(OriginOf(name), methodName, StringComparison.Ordinal))
                {
                    // A state machine: all of it belongs to the method.
                    AddAll(nested, bodies, depth + 1);
                }
                else if (name.StartsWith("<>", StringComparison.Ordinal))
                {
                    // Lambdas of several methods share such a class.
                    Collect(nested, methodName, bodies, depth + 1);
                }
            }
        }

        private void AddAll(TypeDefinitionHandle handle, List<MethodDefinitionHandle> bodies, int depth)
        {
            NameProvider.CheckDepth(depth);
            TypeDefinition type = _metadata.GetTypeDefinition(handle);
            bodies.AddRange(type.GetMethods());
            foreach (TypeDefinitionHandle nested in type.GetNestedTypes())
            {
                AddAll(nested, bodies, depth + 1);
            }
        }

        private void WriteMethod(MethodDefinitionHandle handle)
        {
            MethodDefinition method = _metadata.GetMethodDefinition(handle);
            _text.Append(MethodName(handle)).Append('\n');
            if (method.RelativeVirtualAddress == 0)
            {
                throw new BadImageFormatException("a covered method has no body");
            }

            MethodBodyBlock body = _image.GetMethodBody(method.RelativeVirtualAddress);
            BlobReader code = body.GetILReader();
            int length = code.Length;

            // First pass: where each instruction starts, counted without nop. Jumps are written with these numbers, so
            // that the length of an instruction does not matter. A jump to a nop goes to what follows it.
            var numbers = new Dictionary<int, int>();
            int count = 0;
            while (code.RemainingBytes > 0)
            {
                numbers[code.Offset] = count;
                OpCode operation = ReadOpCode(ref code);
                SkipOperand(ref code, operation.OperandType);
                if (operation.Value != OpCodes.Nop.Value)
                {
                    count++;
                }
            }

            numbers[length] = count;

            code = body.GetILReader();
            while (code.RemainingBytes > 0)
            {
                OpCode operation = ReadOpCode(ref code);
                if (operation.Value == OpCodes.Nop.Value)
                {
                    continue;
                }

                WriteInstruction(ref code, operation, numbers);
            }

            foreach (ExceptionRegion region in body.ExceptionRegions)
            {
                _text.Append(region.Kind.ToString()).Append(' ')
                    .Append(numbers[region.TryOffset]).Append('-').Append(numbers[region.TryOffset + region.TryLength]).Append(' ')
                    .Append(numbers[region.HandlerOffset]).Append('-').Append(numbers[region.HandlerOffset + region.HandlerLength]);
                if (region.Kind == ExceptionRegionKind.Catch)
                {
                    _text.Append(' ').Append(Name(region.CatchType));
                }
                else if (region.Kind == ExceptionRegionKind.Filter)
                {
                    _text.Append(' ').Append(numbers[region.FilterOffset]);
                }

                _text.Append('\n');
            }
        }

        private static OpCode ReadOpCode(ref BlobReader code)
        {
            int value = code.ReadByte();
            if (value == 0xFE)
            {
                value = (value << 8) | code.ReadByte();
            }

            return s_opCodes.TryGetValue(value, out OpCode operation) ? operation : throw new BadImageFormatException("unknown instruction");
        }

        private static void SkipOperand(ref BlobReader code, OperandType type)
        {
            int size = type switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 * ReadTargetCount(ref code),
                _ => 4,
            };
            code.Offset += size;
        }

        // Checked, because a negative number would lead back to an earlier instruction, again and again.
        private static int ReadTargetCount(ref BlobReader code)
        {
            int count = code.ReadInt32();
            return count >= 0 && count <= code.RemainingBytes / 4 ? count : throw new BadImageFormatException("a switch with an impossible number of targets");
        }

        private void WriteInstruction(ref BlobReader code, OpCode operation, Dictionary<int, int> numbers)
        {
            // "ldarg.0", "ldloc.s 5" and "ldc.i4.m1" are short ways to write "ldarg 0", "ldloc 5" and "ldc.i4 -1".
            string name = operation.Name ?? throw new BadImageFormatException("unknown instruction");
            if (name.EndsWith(".s", StringComparison.Ordinal))
            {
                name = name[..^2];
            }
            else if (operation.OperandType == OperandType.InlineNone)
            {
                foreach (string family in new[] { "ldarg.", "ldloc.", "stloc.", "ldc.i4." })
                {
                    if (name.StartsWith(family, StringComparison.Ordinal))
                    {
                        name = family[..^1] + " " + name[family.Length..].Replace("m1", "-1", StringComparison.Ordinal);
                    }
                }
            }

            _text.Append(name);
            switch (operation.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                {
                    int distance = code.ReadSByte();
                    _text.Append(" @").Append(numbers[code.Offset + distance]);
                    break;
                }

                case OperandType.InlineBrTarget:
                {
                    int distance = code.ReadInt32();
                    _text.Append(" @").Append(numbers[code.Offset + distance]);
                    break;
                }

                case OperandType.InlineSwitch:
                {
                    int targets = ReadTargetCount(ref code);
                    int next = code.Offset + (4 * targets);
                    for (int i = 0; i < targets; i++)
                    {
                        _text.Append(" @").Append(numbers[next + code.ReadInt32()]);
                    }

                    break;
                }

                case OperandType.ShortInlineI:
                    _text.Append(' ').Append(code.ReadSByte());
                    break;
                case OperandType.InlineI:
                    _text.Append(' ').Append(code.ReadInt32());
                    break;
                case OperandType.InlineI8:
                    _text.Append(' ').Append(code.ReadInt64());
                    break;
                case OperandType.ShortInlineR:
                    _text.Append(' ').Append(code.ReadSingle().ToString("R", CultureInfo.InvariantCulture));
                    break;
                case OperandType.InlineR:
                    _text.Append(' ').Append(code.ReadDouble().ToString("R", CultureInfo.InvariantCulture));
                    break;
                case OperandType.ShortInlineVar:
                    _text.Append(' ').Append(code.ReadByte());
                    break;
                case OperandType.InlineVar:
                    _text.Append(' ').Append(code.ReadUInt16());
                    break;
                case OperandType.InlineString:
                {
                    string value = _metadata.GetUserString(MetadataTokens.UserStringHandle(code.ReadInt32() & 0x00FFFFFF));
                    _text.Append(' ').Append(value.Length).Append(":\"").Append(value).Append('"');
                    break;
                }

                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineSig:
                    _text.Append(' ').Append(Name(MetadataTokens.EntityHandle(code.ReadInt32())));
                    break;
                default:
                    throw new BadImageFormatException("unknown operand");
            }

            _text.Append('\n');
        }

        private string Name(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    return _names.GetTypeFromDefinition(_metadata, (TypeDefinitionHandle)handle, 0);
                case HandleKind.TypeReference:
                    return _names.GetTypeFromReference(_metadata, (TypeReferenceHandle)handle, 0);
                case HandleKind.TypeSpecification:
                    return _names.GetTypeFromSpecification(_metadata, null, (TypeSpecificationHandle)handle, 0);
                case HandleKind.MethodDefinition:
                    return MethodName((MethodDefinitionHandle)handle);
                case HandleKind.FieldDefinition:
                {
                    FieldDefinition field = _metadata.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return field.DecodeSignature(_names, null) + " " + Name(field.GetDeclaringType()) + "::" + Normalise(_metadata.GetString(field.Name));
                }

                case HandleKind.MemberReference:
                {
                    MemberReference member = _metadata.GetMemberReference((MemberReferenceHandle)handle);
                    string qualified = Name(member.Parent) + "::" + Normalise(_metadata.GetString(member.Name));
                    return member.GetKind() == MemberReferenceKind.Field
                        ? member.DecodeFieldSignature(_names, null) + " " + qualified
                        : NameProvider.Signature(member.DecodeMethodSignature(_names, null), qualified);
                }

                case HandleKind.MethodSpecification:
                {
                    MethodSpecification method = _metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return Name(method.Method) + " with <" + string.Join(", ", method.DecodeSignature(_names, null)) + ">";
                }

                case HandleKind.StandaloneSignature:
                    return NameProvider.Signature(_metadata.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(_names, null), "calli");
                default:
                    throw new BadImageFormatException("unexpected reference");
            }
        }

        private string MethodName(MethodDefinitionHandle handle)
        {
            MethodDefinition method = _metadata.GetMethodDefinition(handle);
            return NameProvider.Signature(method.DecodeSignature(_names, null), Name(method.GetDeclaringType()) + "::" + Normalise(_metadata.GetString(method.Name)));
        }
    }

    /// <summary>Turns the types in a signature into their full names, without the assembly they come from.</summary>
    private sealed class NameProvider : ISignatureTypeProvider<string, object?>
    {
        private int _depth;

        /// <summary>In a damaged file a type can be nested in itself. The stack overflow that would follow cannot be caught.</summary>
        public static void CheckDepth(int depth)
        {
            if (depth > 32)
            {
                throw new BadImageFormatException("types are nested too deeply");
            }
        }

        public static string Qualified(MetadataReader reader, StringHandle nameSpace, StringHandle name)
            => nameSpace.IsNil ? Normalise(reader.GetString(name)) : reader.GetString(nameSpace) + "." + Normalise(reader.GetString(name));

        public static string Signature(MethodSignature<string> signature, string name)
            => (signature.Header.IsInstance ? "instance " : string.Empty) + signature.ReturnType + " " + name
                + (signature.GenericParameterCount == 0 ? string.Empty : "`" + signature.GenericParameterCount.ToString(CultureInfo.InvariantCulture))
                + "(" + string.Join(", ", signature.ParameterTypes) + ")";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            string name = string.Empty;
            for (int depth = 0; ; depth++)
            {
                CheckDepth(depth);
                TypeDefinition type = reader.GetTypeDefinition(handle);
                name = Qualified(reader, type.Namespace, type.Name) + name;
                if (!type.IsNested)
                {
                    return name;
                }

                name = "+" + name;
                handle = type.GetDeclaringType();
            }
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            string name = string.Empty;
            for (int depth = 0; ; depth++)
            {
                CheckDepth(depth);
                TypeReference type = reader.GetTypeReference(handle);
                name = Qualified(reader, type.Namespace, type.Name) + name;
                if (type.ResolutionScope.Kind != HandleKind.TypeReference)
                {
                    return name;
                }

                name = "+" + name;
                handle = (TypeReferenceHandle)type.ResolutionScope;
            }
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            CheckDepth(++_depth);
            string name = reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
            _depth--;
            return name;
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode.ToString();

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(", ", typeArguments) + ">";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPinnedType(string elementType) => elementType + " pinned";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";

        public string GetFunctionPointerType(MethodSignature<string> signature) => Signature(signature, "*");

        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index.ToString(CultureInfo.InvariantCulture);

        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index.ToString(CultureInfo.InvariantCulture);
    }
}
