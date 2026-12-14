using Opc.Ua;
using Opc.Ua.Client;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector.OpcUa;

/// <summary>Browses an OPC UA server's address space for the web interface's tag import.</summary>
public static class OpcUaBrowser
{
    private static readonly QualifiedName EuRange = new(BrowseNames.EURange);
    private static readonly QualifiedName EngineeringUnits = new(BrowseNames.EngineeringUnits);

    /// <summary>
    /// Lists the children of <paramref name="startNode"/> (Objects folder when null). With
    /// <paramref name="recursive"/>, walks the tree below it and returns only variables, up to
    /// <paramref name="maxNodes"/>.
    /// </summary>
    public static async Task<CommandResult> BrowseAsync(ISession session, string? startNode, bool recursive, int maxNodes, CancellationToken ct)
    {
        var result = new CommandResult();
        var start = string.IsNullOrWhiteSpace(startNode) ? ObjectIds.ObjectsFolder : OpcUaSource.ResolveNodeId(session, startNode);
        var browser = new Browser(session, new BrowserOptions
        {
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
            IncludeSubtypes = true,
            NodeClassMask = (int)(NodeClass.Object | NodeClass.Variable),
            ResultMask = (uint)BrowseResultMask.All,
            // Ask for references in pages: a folder with tens of thousands of items in one answer exceeds the
            // message size limit (BadEncodingLimitsExceeded). The Browser fetches the rest with BrowseNext.
            MaxReferencesReturned = 1000,
            MaxNodesPerBrowse = 500,
        });

        var nodes = new List<(BrowseNode Node, NodeId Id)>();
        var seen = new HashSet<NodeId> { start };
        var level = new List<(NodeId Id, string Path)> { (start, "") };
        while (level.Count > 0 && !result.Truncated)
        {
            var refs = await browser.BrowseAsync(level.Select(l => l.Id).ToList(), ct);
            var next = new List<(NodeId Id, string Path)>();
            for (var i = 0; i < level.Count; i++)
            {
                if (i >= refs.Results.Count || refs.Results[i] is null) continue;
                foreach (var r in refs.Results[i])
                {
                    if (r.ReferenceTypeId == ReferenceTypeIds.HasProperty) continue;
                    var id = ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
                    if (NodeId.IsNull(id) || !seen.Add(id)) continue;
                    // Skip the server's own diagnostics when walking a tree.
                    if (recursive && id.NamespaceIndex == 0) continue;
                    var name = r.DisplayName?.Text ?? r.BrowseName?.Name ?? id.ToString();
                    var path = level[i].Path.Length == 0 ? name : level[i].Path + "/" + name;
                    var node = new BrowseNode
                    {
                        NodeId = Format(session, id),
                        DisplayName = name,
                        Path = path,
                        NodeClass = r.NodeClass.ToString(),
                        HasChildren = r.NodeClass == NodeClass.Object,
                    };
                    if (r.NodeClass == NodeClass.Object && recursive) next.Add((id, path));
                    if (!recursive || r.NodeClass == NodeClass.Variable) nodes.Add((node, id));
                    if (nodes.Count >= maxNodes) { result.Truncated = true; break; }
                }
                if (result.Truncated) break;
            }
            if (!recursive) break;
            level = next;
        }

        await DescribeVariablesAsync(session, nodes.Where(n => n.Node.NodeClass == nameof(NodeClass.Variable)).ToList(), ct);
        result.Nodes = nodes.Select(n => n.Node).ToList();
        return result;
    }

    /// <summary>Reads data type, value, description, engineering units and range of variables (in batches).</summary>
    private static async Task DescribeVariablesAsync(ISession session, List<(BrowseNode Node, NodeId Id)> vars, CancellationToken ct)
    {
        foreach (var chunk in vars.Chunk(ChunkSize(session)))
        {
            var read = new ReadValueIdCollection();
            foreach (var (_, id) in chunk)
            {
                read.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.DataType });
                read.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.ValueRank });
                read.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.Description });
                read.Add(new ReadValueId { NodeId = id, AttributeId = Attributes.Value });
            }
            var resp = await session.ReadAsync(null, 0, TimestampsToReturn.Source, read, ct);
            for (var i = 0; i < chunk.Length; i++)
            {
                var n = chunk[i].Node;
                var dt = resp.Results[i * 4].Value as NodeId;
                if (dt is not null)
                {
                    var bt = TypeInfo.GetBuiltInType(dt, session.TypeTree);
                    n.DataType = bt == BuiltInType.Null ? dt.ToString() : bt.ToString();
                }
                n.IsArray = resp.Results[i * 4 + 1].Value is int rank && rank >= 0;
                n.Description = (resp.Results[i * 4 + 2].Value as LocalizedText)?.Text;
                var v = resp.Results[i * 4 + 3];
                n.Quality = Opc.Ua.StatusCodes.GetBrowseName(v.StatusCode.Code);
                n.Value = v.Value switch { null => null, string s => s.Length > 80 ? s[..80] + "…" : s, Array => "(array)", var o => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) };
                if (v.SourceTimestamp > DateTime.MinValue) n.Timestamp = new DateTimeOffset(DateTime.SpecifyKind(v.SourceTimestamp, DateTimeKind.Utc));
            }

            // Engineering units and EURange (AnalogItemType properties), where present.
            var paths = new BrowsePathCollection();
            foreach (var (_, id) in chunk)
            {
                paths.Add(Path(id, EuRange));
                paths.Add(Path(id, EngineeringUnits));
            }
            var tr = await session.TranslateBrowsePathsToNodeIdsAsync(null, paths, ct);
            var propRead = new ReadValueIdCollection();
            var targets = new List<(int Index, bool IsRange)>();
            for (var i = 0; i < tr.Results.Count; i++)
            {
                var res = tr.Results[i];
                if (Opc.Ua.StatusCode.IsBad(res.StatusCode) || res.Targets.Count == 0) continue;
                var pid = ExpandedNodeId.ToNodeId(res.Targets[0].TargetId, session.NamespaceUris);
                if (NodeId.IsNull(pid)) continue;
                propRead.Add(new ReadValueId { NodeId = pid, AttributeId = Attributes.Value });
                targets.Add((i / 2, i % 2 == 0));
            }
            if (propRead.Count == 0) continue;
            var pr = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, propRead, ct);
            for (var j = 0; j < targets.Count; j++)
            {
                var n = chunk[targets[j].Index].Node;
                var val = pr.Results[j].Value is ExtensionObject eo ? eo.Body : pr.Results[j].Value;
                if (targets[j].IsRange && val is Opc.Ua.Range range)
                {
                    n.RangeLow = range.Low;
                    n.RangeHigh = range.High;
                }
                else if (!targets[j].IsRange && val is EUInformation eu)
                {
                    n.Unit = eu.DisplayName?.Text;
                }
            }
        }
    }

    /// <summary>
    /// Variables described per round trip: 500 (4 reads and 2 browse paths each), or fewer when the server
    /// says it accepts fewer operations per call (servers refuse a larger call with BadTooManyOperations).
    /// </summary>
    private static int ChunkSize(ISession session)
    {
        var size = 500;
        var limits = session.OperationLimits;
        if (limits?.MaxNodesPerRead is > 0 and var r) size = (int)Math.Min(size, r / 4);
        if (limits?.MaxNodesPerTranslateBrowsePathsToNodeIds is > 0 and var t) size = (int)Math.Min(size, t / 2);
        return Math.Max(size, 1);
    }

    private static BrowsePath Path(NodeId start, QualifiedName name) => new()
    {
        StartingNode = start,
        RelativePath = new RelativePath
        {
            Elements = [new RelativePathElement { ReferenceTypeId = ReferenceTypeIds.HasProperty, IsInverse = false, IncludeSubtypes = true, TargetName = name }],
        },
    };

    /// <summary>Node id text with the namespace URI (nsu=...) instead of the index, except for namespace 0.</summary>
    public static string Format(ISession session, NodeId id)
    {
        if (id.NamespaceIndex == 0) return id.ToString();
        var uri = session.NamespaceUris.GetString(id.NamespaceIndex);
        return new ExpandedNodeId(id, uri).ToString();
    }
}
