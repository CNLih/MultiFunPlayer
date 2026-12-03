using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: ManagedMethodParity.dll <frozen.dll> <published.dll>");
    return 2;
}

var frozen = ReadMethods(args[0]);
var published = ReadMethods(args[1]);
var different = frozen.Keys.Union(published.Keys)
    .Where(token => !frozen.TryGetValue(token, out var left) || !published.TryGetValue(token, out var right) || left != right)
    .Select(token => new {
        token = $"0x{token:x8}",
        frozen = frozen.TryGetValue(token, out var old) ? $"{old.Owner}.{old.Name}" : null,
        published = published.TryGetValue(token, out var current) ? $"{current.Owner}.{current.Name}" : null,
    }).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new {
    scope = "MethodDef tokens, declaring types, names, signature blobs and complete method bodies; not full PE or execution equivalence",
    frozenMethods = frozen.Count, publishedMethods = published.Count, differences = different.Length, examples = different.Take(10),
}));
return different.Length == 0 && frozen.Count > 0 ? 0 : 1;

static Dictionary<int, (string Owner, string Name, string Signature, string Body)> ReadMethods(string path)
{
    using var reader = new PEReader(File.OpenRead(path));
    var metadata = reader.GetMetadataReader();
    string TypeName(TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        var parent = type.GetDeclaringType();
        return parent.IsNil ? $"{metadata.GetString(type.Namespace)}.{name}" : $"{TypeName(parent)}+{name}";
    }
    return metadata.MethodDefinitions.ToDictionary(handle => MetadataTokens.GetToken(handle), handle =>
    {
        var method = metadata.GetMethodDefinition(handle);
        var rva = method.RelativeVirtualAddress;
        var body = rva == 0 ? Array.Empty<byte>() : reader.GetSectionData(rva).GetContent(0, reader.GetMethodBody(rva).Size).ToArray();
        return (TypeName(method.GetDeclaringType()), metadata.GetString(method.Name),
            Convert.ToHexString(metadata.GetBlobBytes(method.Signature)), Convert.ToHexString(SHA256.HashData(body)));
    });
}
