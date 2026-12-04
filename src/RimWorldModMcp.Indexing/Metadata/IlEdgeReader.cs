using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RimWorldModMcp.Indexing.Metadata;

/// <summary>關係圖的一條邊。兩端都是 <see cref="GraphKeys"/> 格式的鍵。</summary>
public sealed record CodeEdge(string Source, string Kind, string Target);

/// <summary>code_edge.kind 的值。</summary>
public static class EdgeKinds
{
    public const string Call = "call";
    public const string NewObj = "newobj";
    public const string FieldRead = "field_read";
    public const string FieldWrite = "field_write";
    public const string Ldftn = "ldftn";
    public const string Extends = "extends";
    public const string Implements = "implements";
    public const string Overrides = "overrides";
}

/// <summary>
/// 掃描組件的 IL，擷取呼叫、建構、欄位存取與繼承關係。
///
/// <para>
/// 用 IL 而不是文字解析：<c>needs[i].NeedInterval()</c> 在 IL 裡就是一條指向
/// <c>Verse.Need.NeedInterval</c> 的 callvirt，目標是編譯器解析過的確切成員，
/// 不必猜 <c>needs[i]</c> 的型別。
/// </para>
/// <para>
/// 編譯器產生的程式碼歸回原本的成員：lambda（<c>&lt;Owner&gt;b__12_0</c>）、閉包類別、
/// iterator／async 狀態機（<c>&lt;Owner&gt;d__12.MoveNext</c>）裡的呼叫都算 Owner 的。
/// RimWorld 大量用 <c>yield</c>（GetGizmos 等），不歸回去的話這些呼叫會整批消失。
/// 屬性與事件的存取子（get_X、set_X、add_X、remove_X）一律以屬性／事件本身為節點，
/// 與 symbol 表一致。
/// </para>
/// </summary>
public static class IlEdgeReader
{
    /// <summary>
    /// 目標落在這些命名空間的邊不存：List.Add、string.Format 之類的呼叫端數以萬計，
    /// 卻沒人會問「誰呼叫 List.Add」。UnityEngine 保留——Widgets／GUI 的呼叫端是 Mod 作者會查的。
    /// </summary>
    private static readonly string[] IgnoredTargetPrefixes = ["System.", "Microsoft.", "Mono."];

    /// <summary>讀出組件的所有邊。呼叫端負責處理檔案讀取與格式錯誤。</summary>
    public static IReadOnlyCollection<CodeEdge> Read(string assemblyPath)
    {
        var edges = new HashSet<CodeEdge>();

        // 與 AssemblySymbolReader 相同：整個讀進記憶體，不鎖住 DLL。
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);

        if (!peReader.HasMetadata)
        {
            return edges;
        }

        var reader = peReader.GetMetadataReader();
        var scanner = new Scanner(reader, edges);

        foreach (var handle in reader.TypeDefinitions)
        {
            scanner.ScanType(peReader, handle);
        }

        return edges;
    }

    private sealed class Scanner(MetadataReader reader, HashSet<CodeEdge> edges)
    {
        private readonly Dictionary<TypeDefinitionHandle, TypeDefinitionHandle?> _owners = [];

        internal void ScanType(PEReader peReader, TypeDefinitionHandle handle)
        {
            var owner = OwnerType(handle);

            // <Module>、<PrivateImplementationDetails>、匿名型別：沒有可歸屬的使用者成員。
            if (owner is not { } ownerHandle)
            {
                return;
            }

            var type = reader.GetTypeDefinition(handle);
            var ownerKey = DefinitionKey(ownerHandle);
            var isOwnType = ownerHandle == handle;

            if (isOwnType)
            {
                AddTypeEdges(type, ownerKey);
            }

            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                var member = SourceMember(handle, ownerHandle, reader.GetString(method.Name));

                if (member is null)
                {
                    continue;
                }

                var source = ownerKey + "." + member;

                if (isOwnType)
                {
                    AddOverrideEdge(type, method, source, member);
                }

                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                try
                {
                    var il = peReader.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
                    ScanIl(ref il, source);
                }
                catch (Exception e) when (e is BadImageFormatException or ArgumentException)
                {
                    // 單一方法體壞掉（混淆器常見）不影響其餘方法。運算元解錯位時讀到的 token
                    // 不合法，MetadataTokens.EntityHandle 丟的是 ArgumentException（"Invalid token"）。
                }
            }
        }

        private void AddTypeEdges(TypeDefinition type, string typeKey)
        {
            var baseKey = BaseTypeKey(type);

            if (baseKey is not null)
            {
                Add(typeKey, EdgeKinds.Extends, baseKey);
            }

            foreach (var implementation in type.GetInterfaceImplementations())
            {
                var key = TypeKey(reader.GetInterfaceImplementation(implementation).Interface);

                if (key is not null)
                {
                    Add(typeKey, EdgeKinds.Implements, key);
                }
            }
        }

        /// <summary>
        /// override（Virtual 且非 NewSlot）記一條指向「直接基底.同名成員」的邊。
        /// 實際宣告處可能在更上層，查詢時再沿 extends 往上找，這裡不必載入其他組件。
        /// </summary>
        private void AddOverrideEdge(TypeDefinition type, MethodDefinition method, string source, string member)
        {
            var attributes = method.Attributes;

            if (!attributes.HasFlag(MethodAttributes.Virtual) || attributes.HasFlag(MethodAttributes.NewSlot))
            {
                return;
            }

            var baseKey = BaseTypeKey(type);

            if (baseKey is not null)
            {
                Add(source, EdgeKinds.Overrides, baseKey + "." + member);
            }
        }

        private string? BaseTypeKey(TypeDefinition type)
        {
            var key = TypeKey(type.BaseType);
            return key is "System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate" ? null : key;
        }

        private void ScanIl(ref BlobReader il, string source)
        {
            while (il.RemainingBytes > 0)
            {
                int code = il.ReadByte();

                if (code == 0xFE)
                {
                    code = 0xFE00 | il.ReadByte();
                }

                switch (code)
                {
                    case 0x28: // call
                    case 0x6F: // callvirt
                        Add(source, EdgeKinds.Call, MemberKey(ReadToken(ref il)));
                        break;
                    case 0x73: // newobj
                        Add(source, EdgeKinds.NewObj, DeclaringTypeKey(ReadToken(ref il)));
                        break;
                    case 0x7B: // ldfld
                    case 0x7C: // ldflda
                    case 0x7E: // ldsfld
                    case 0x7F: // ldsflda
                        Add(source, EdgeKinds.FieldRead, MemberKey(ReadToken(ref il)));
                        break;
                    case 0x7D: // stfld
                    case 0x80: // stsfld
                        Add(source, EdgeKinds.FieldWrite, MemberKey(ReadToken(ref il)));
                        break;
                    case 0xFE06: // ldftn
                    case 0xFE07: // ldvirtftn
                        Add(source, EdgeKinds.Ldftn, MemberKey(ReadToken(ref il)));
                        break;
                    default:
                        SkipOperand(ref il, code);
                        break;
                }
            }
        }

        private static EntityHandle ReadToken(ref BlobReader il) => MetadataTokens.EntityHandle(il.ReadInt32());

        private void Add(string source, string kind, string? target)
        {
            if (target is null || target == source)
            {
                return;
            }

            foreach (var prefix in IgnoredTargetPrefixes)
            {
                if (target.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return;
                }
            }

            edges.Add(new CodeEdge(source, kind, target));
        }

        /// <summary>方法或欄位引用的圖鍵；指向編譯器產生的成員時回 null。</summary>
        private string? MemberKey(EntityHandle handle)
        {
            try
            {
                switch (handle.Kind)
                {
                    case HandleKind.MethodDefinition:
                    {
                        var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                        return MemberKey(method.GetDeclaringType(), reader.GetString(method.Name));
                    }
                    case HandleKind.FieldDefinition:
                    {
                        var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                        return MemberKey(field.GetDeclaringType(), reader.GetString(field.Name));
                    }
                    case HandleKind.MemberReference:
                    {
                        var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                        return MemberKey(reference.Parent, reader.GetString(reference.Name));
                    }
                    case HandleKind.MethodSpecification:
                        return MemberKey(reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                    default:
                        return null;
                }
            }
            catch (BadImageFormatException)
            {
                return null;
            }
        }

        private string? MemberKey(EntityHandle declaringType, string name)
        {
            var typeKey = TypeKey(declaringType);

            if (typeKey is null || name.StartsWith('<'))
            {
                return null;
            }

            return typeKey + "." + MemberName(name, typeKey);
        }

        /// <summary>newobj 的目標記成型別本身：「誰建立了 Pawn」比「誰呼叫了某個建構子多載」好用。</summary>
        private string? DeclaringTypeKey(EntityHandle constructor)
        {
            try
            {
                return constructor.Kind switch
                {
                    HandleKind.MethodDefinition => TypeKey(reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()),
                    HandleKind.MemberReference => TypeKey(reader.GetMemberReference((MemberReferenceHandle)constructor).Parent),
                    _ => null,
                };
            }
            catch (BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>型別的圖鍵。陣列、泛型參數、編譯器產生的型別回 null。</summary>
        private string? TypeKey(EntityHandle handle)
        {
            if (handle.IsNil)
            {
                return null;
            }

            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                {
                    var definition = (TypeDefinitionHandle)handle;
                    return OwnerType(definition) == definition ? DefinitionKey(definition) : null;
                }
                case HandleKind.TypeReference:
                {
                    var name = MetadataNames.FullName(reader, reader.GetTypeReference((TypeReferenceHandle)handle));
                    return name.Contains('<') ? null : GraphKeys.FromMetadataTypeName(name);
                }
                case HandleKind.TypeSpecification:
                {
                    var definition = AssemblySymbolReader.GenericDefinitionHandle(reader, (TypeSpecificationHandle)handle);
                    return definition.IsNil || definition.Kind == HandleKind.TypeSpecification ? null : TypeKey(definition);
                }
                default:
                    return null;
            }
        }

        private string DefinitionKey(TypeDefinitionHandle handle)
            => GraphKeys.FromMetadataTypeName(MetadataNames.FullName(reader, reader.GetTypeDefinition(handle)));

        /// <summary>
        /// 編譯器產生的型別歸屬到哪個使用者型別：自己就是使用者型別時回自己，
        /// 巢在使用者型別裡的閉包／狀態機回最近的使用者外層，頂層的產生型別回 null。
        /// </summary>
        private TypeDefinitionHandle? OwnerType(TypeDefinitionHandle handle)
        {
            if (_owners.TryGetValue(handle, out var cached))
            {
                return cached;
            }

            var chain = new List<TypeDefinitionHandle>();
            var current = handle;

            while (chain.Count < 64)
            {
                chain.Add(current);
                var type = reader.GetTypeDefinition(current);

                if (!type.IsNested)
                {
                    break;
                }

                current = type.GetDeclaringType();
            }

            // chain 由內往外；從最外層往內找第一個產生的型別，它的外層就是歸屬。
            TypeDefinitionHandle? owner = handle;

            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (reader.GetString(reader.GetTypeDefinition(chain[i]).Name).StartsWith('<'))
                {
                    owner = i == chain.Count - 1 ? null : chain[i + 1];
                    break;
                }
            }

            _owners[handle] = owner;
            return owner;
        }

        /// <summary>
        /// 方法在圖上代表的成員名稱。編譯器產生的方法從名稱（&lt;Owner&gt;b__0）
        /// 或所在的狀態機型別（&lt;Owner&gt;d__5）取回 Owner；都取不到（閉包的建構子、
        /// &lt;&gt;c 的靜態建構子）就回 null，不建邊。
        /// </summary>
        private string? SourceMember(TypeDefinitionHandle type, TypeDefinitionHandle owner, string name)
        {
            var ownerName = SimpleTypeName(owner);

            if (name.StartsWith('<'))
            {
                var original = AngleName(name);
                return string.IsNullOrEmpty(original) ? null : MemberName(original, ownerName);
            }

            if (type == owner)
            {
                return MemberName(name, ownerName);
            }

            for (var current = type; current != owner; current = reader.GetTypeDefinition(current).GetDeclaringType())
            {
                var original = AngleName(reader.GetString(reader.GetTypeDefinition(current).Name));

                if (!string.IsNullOrEmpty(original))
                {
                    return MemberName(original, ownerName);
                }
            }

            return null;
        }

        private string SimpleTypeName(TypeDefinitionHandle handle)
            => MetadataNames.SplitArity(reader.GetString(reader.GetTypeDefinition(handle).Name)).Name;

        /// <summary>&lt;Owner&gt;b__12_0 → Owner；&lt;&gt;c → 空字串；不是這種形式回 null。</summary>
        private static string? AngleName(string name)
        {
            if (!name.StartsWith('<'))
            {
                return null;
            }

            var close = name.IndexOf('>');
            return close < 0 ? null : name[1..close];
        }

        /// <summary>與 symbol 表一致的成員名：存取子換成屬性／事件，建構子換成型別名。</summary>
        private static string MemberName(string name, string typeKeyOrName)
        {
            if (name is ".ctor" or ".cctor")
            {
                var separator = Math.Max(typeKeyOrName.LastIndexOf('.'), typeKeyOrName.LastIndexOf('+'));
                return typeKeyOrName[(separator + 1)..];
            }

            foreach (var prefix in (ReadOnlySpan<string>)["get_", "set_", "add_", "remove_"])
            {
                if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return name[prefix.Length..];
                }
            }

            // 明確介面實作的名稱帶泛型引數（IEnumerable<Verse.Thing>.GetEnumerator）。
            return GraphKeys.FromSymbol(name);
        }

        /// <summary>依 ECMA-335 的運算元格式跳過非關注指令的運算元。</summary>
        private static void SkipOperand(ref BlobReader il, int code)
        {
            switch (code)
            {
                case 0x45: // switch
                {
                    // 先讀出分支數再移動：寫成 il.Offset += 4 * il.ReadInt32() 時，
                    // 複合指派會先取舊的 Offset，ReadInt32 前進的 4 個位元組就被蓋掉。
                    var targets = il.ReadInt32();
                    il.Offset += 4 * targets;
                    return;
                }
                case 0x21: // ldc.i8
                case 0x23: // ldc.r8
                    il.Offset += 8;
                    return;
                case >= 0x0E and <= 0x13: // ldarg.s … stloc.s
                case 0x1F: // ldc.i4.s
                case >= 0x2B and <= 0x37: // 短分支
                case 0xDE: // leave.s
                case 0xFE12: // unaligned.
                case 0xFE19: // no.
                    il.Offset += 1;
                    return;
                case >= 0xFE09 and <= 0xFE0E: // ldarg … stloc
                    il.Offset += 2;
                    return;
                case 0x20 or 0x22 or 0x27 or 0x29: // ldc.i4、ldc.r4、jmp、calli
                case >= 0x38 and <= 0x44: // 長分支
                case 0x70 or 0x71 or 0x72 or 0x74 or 0x75 or 0x79: // cpobj、ldobj、ldstr、castclass、isinst、unbox
                case 0x81 or 0x8C or 0x8D or 0x8F or 0xA3 or 0xA4 or 0xA5: // stobj、box、newarr、ldelema、ldelem、stelem、unbox.any
                case 0xC2 or 0xC6 or 0xD0 or 0xDD: // refanyval、mkrefany、ldtoken、leave
                case 0xFE15 or 0xFE16 or 0xFE1C: // initobj、constrained.、sizeof
                    il.Offset += 4;
                    return;
                default:
                    return;
            }
        }
    }
}
