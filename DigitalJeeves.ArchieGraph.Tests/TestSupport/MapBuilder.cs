using System.Security.Cryptography;
using System.Text;

namespace DigitalJeeves.ArchieGraph.Tests.TestSupport;

/// <summary>
/// Builds valid, canonical <see cref="ImplMapDocument"/> instances so tests do not hand-roll JSON.
/// Type names are given without the <c>T:</c> prefix; every file a node or test names is added to
/// <c>sources</c> with a deterministic fake OID.
/// </summary>
internal sealed class MapBuilder
{
    private readonly ImplMapDocument _document = new();

    /// <summary>A deterministic, lowercase 40-hex OID derived from <paramref name="seed"/>.</summary>
    public static string Oid(string seed)
    {
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(seed)));
    }

    /// <summary>Adds a source file; the OID defaults to <see cref="Oid"/> of the path.</summary>
    public MapBuilder Source(string path, string? oid = null)
    {
        _document.Sources[path] = oid ?? Oid(path);
        return this;
    }

    /// <summary>Adds a type node declared in <paramref name="file"/>.</summary>
    public MapBuilder Type(string name, string file, int line = 1, string visibility = "public")
    {
        EnsureSource(file);
        _document.Nodes.Add(new ImplMapNode
        {
            Id = ImplMap.TypeNodeId(name),
            Kind = "type",
            File = file,
            Line = line,
            Visibility = visibility,
        });
        return this;
    }

    /// <summary>Adds a file node for <paramref name="path"/>.</summary>
    public MapBuilder FileNode(string path)
    {
        EnsureSource(path);
        _document.Nodes.Add(new ImplMapNode
        {
            Id = ImplMap.FileNodeId(path),
            Kind = "file",
            File = path,
        });
        return this;
    }

    /// <summary>Adds an edge between two type names.</summary>
    public MapBuilder Edge(string from, string kind, string to)
    {
        _document.Edges.Add(new ImplMapEdge
        {
            From = ImplMap.TypeNodeId(from),
            Kind = kind,
            To = ImplMap.TypeNodeId(to),
        });
        return this;
    }

    /// <summary>Adds a test that names the given type names.</summary>
    public MapBuilder Test(string name, string file, params string[] exercises)
    {
        EnsureSource(file);
        _document.Tests.Add(new ImplMapTest
        {
            Test = name,
            File = file,
            Exercises = exercises.Select(ImplMap.TypeNodeId).ToList(),
        });
        return this;
    }

    /// <summary>Sorts every collection into canonical order and returns the document.</summary>
    public ImplMapDocument Build()
    {
        ImplMap.Normalize(_document);
        return _document;
    }

    private void EnsureSource(string path)
    {
        if (!_document.Sources.ContainsKey(path))
        {
            Source(path);
        }
    }
}
