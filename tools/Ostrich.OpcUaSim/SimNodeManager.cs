using Opc.Ua;
using Opc.Ua.Server;

namespace Ostrich.OpcUaSim;

/// <summary>Builds the simulated address space and updates it on a timer.</summary>
public sealed class SimNodeManager : CustomNodeManager2
{
    private readonly SimOptions _options;
    private readonly List<SimTag> _tags = [];
    private readonly Random _rng = new(42);
    private Timer? _timer;
    private long _tick;

    public SimNodeManager(IServerInternal server, ApplicationConfiguration configuration, SimOptions options)
        : base(server, configuration, server.Telemetry.CreateLogger<SimNodeManager>(), SimOptions.NamespaceUri)
    {
        _options = options;
        SystemContext.NodeIdFactory = this;
    }

    public int TagCount => _tags.Count;

    /// <summary>Child nodes (EURange, EngineeringUnits) get ids from their parent's: "Line1.Flow_EURange".</summary>
    public override NodeId New(ISystemContext context, NodeState node) =>
        node is BaseInstanceState { Parent: { NodeId.Identifier: string id } parent } instance
            ? new NodeId(id + "_" + instance.SymbolicName, parent.NodeId.NamespaceIndex)
            : node.NodeId;

    public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
    {
        lock (Lock)
        {
            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var refs))
                externalReferences[ObjectIds.ObjectsFolder] = refs = [];

            var root = Folder(null, "Plant", "Plant");
            root.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
            refs.Add(new NodeStateReference(ReferenceTypes.Organizes, false, root.NodeId));
            root.EventNotifier = EventNotifiers.SubscribeToEvents;
            AddRootNotifier(root);

            for (var n = 1; n <= _options.Lines; n++)
            {
                var l = n; // captured by the simulation lambdas
                var line = Folder(root, $"Plant/Line{l}", $"Line{l}");
                var tank = Folder(line, $"Plant/Line{l}/Tank1", "Tank1");
                var pump = Folder(line, $"Plant/Line{l}/Pump1", "Pump1");
                var phase = l * 0.7;
                Analog(tank, $"Line{l}.Tank1.Level", "Level", "%", 0, 100, t => 50 + 30 * Math.Sin(t / 300.0 + phase) + Noise(0.2));
                Analog(tank, $"Line{l}.Tank1.Temperature", "Temperature", "°C", 0, 120, t => 65 + 5 * Math.Sin(t / 1800.0 + phase) + Noise(0.05));
                Analog(line, $"Line{l}.Flow", "Flow", "m³/h", 0, 250, t => Math.Max(0, 120 + 40 * Math.Sin(t / 120.0 + phase) + Noise(2)));
                Var(pump, $"Line{l}.Pump1.Running", "Running", DataTypeIds.Boolean, t => (t / 60 + l) % 5 != 0);
                Analog(pump, $"Line{l}.Pump1.Speed", "Speed", "%", 0, 100, t => (t / 60 + l) % 5 != 0 ? 40 + 10 * ((t / 180 + l) % 5) : 0.0);
                Analog(line, $"Line{l}.Totaliser", "Totaliser", "m³", 0, 1e9, t => Math.Round(t * (0.03 + 0.001 * l), 3));
                Var(line, $"Line{l}.Mode", "Mode", DataTypeIds.Int32, t => (int)((t / 600 + l) % 3));
                Var(line, $"Line{l}.BatchId", "BatchId", DataTypeIds.String, t => $"B{l:D2}-{t / 300:D6}");
            }

            var statics = Folder(root, "Plant/Static", "Static");
            Analog(statics, "Static.Setpoint", "Setpoint", "bar", 0, 10, _ => 4.5);
            Var(statics, "Static.Enabled", "Enabled", DataTypeIds.Boolean, _ => true);

            if (_options.Bulk > 0)
            {
                var bulk = Folder(root, "Plant/Bulk", "Bulk");
                for (var n = 1; n <= _options.Bulk; n++)
                {
                    var i = n;
                    var ph = i * 0.37;
                    var period = 60 + i % 600;
                    Analog(bulk, $"Bulk.Analog{i:D5}", $"Analog{i:D5}", "", 0, 100, t => 50 + 40 * Math.Sin(t / (double)period + ph) + Noise(0.5));
                }
            }

            AddPredefinedNode(SystemContext, root);
            Update();
            _timer = new Timer(_ => Update(), null, _options.RateMs, _options.RateMs);
        }
    }

    private double Noise(double amplitude) => (_rng.NextDouble() - 0.5) * 2 * amplitude;

    private void Update()
    {
        lock (Lock)
        {
            var now = DateTime.UtcNow;
            var t = (long)(now - DateTime.UnixEpoch).TotalSeconds;
            Interlocked.Increment(ref _tick);
            foreach (var tag in _tags)
            {
                var v = tag.Next(t);
                if (Equals(v, tag.Node.Value)) continue; // only changes get a new timestamp, like real PLC tags
                tag.Node.Value = v;
                tag.Node.Timestamp = now;
                tag.Node.StatusCode = StatusCodes.Good;
                tag.Node.ClearChangeMasks(SystemContext, false);
            }
        }
    }

    private FolderState Folder(NodeState? parent, string path, string name)
    {
        var f = new FolderState(parent)
        {
            SymbolicName = name,
            ReferenceTypeId = ReferenceTypes.Organizes,
            TypeDefinitionId = ObjectTypeIds.FolderType,
            NodeId = new NodeId(path, NamespaceIndex),
            BrowseName = new QualifiedName(name, NamespaceIndex),
            DisplayName = new LocalizedText("en", name),
            EventNotifier = EventNotifiers.None,
        };
        parent?.AddChild(f);
        return f;
    }

    private void Var(NodeState parent, string id, string name, NodeId dataType, Func<long, object> next)
    {
        var v = new BaseDataVariableState(parent)
        {
            SymbolicName = name,
            ReferenceTypeId = ReferenceTypes.Organizes,
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            NodeId = new NodeId(id, NamespaceIndex),
            BrowseName = new QualifiedName(name, NamespaceIndex),
            DisplayName = new LocalizedText("en", name),
            DataType = dataType,
            ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTime.UtcNow,
        };
        parent.AddChild(v);
        _tags.Add(new SimTag(v, next));
    }

    private void Analog(NodeState parent, string id, string name, string unit, double lo, double hi, Func<long, double> next)
    {
        var v = new AnalogItemState(parent)
        {
            BrowseName = new QualifiedName(name, NamespaceIndex),
        };
        v.EngineeringUnits = new PropertyState<EUInformation>(v)
        {
            BrowseName = BrowseNames.EngineeringUnits,
            DisplayName = BrowseNames.EngineeringUnits,
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.EUInformation,
            ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
        };
        v.Create(SystemContext, new NodeId(id, NamespaceIndex), v.BrowseName, null, true);
        v.NodeId = new NodeId(id, NamespaceIndex);
        v.SymbolicName = name;
        v.DisplayName = new LocalizedText("en", name);
        v.ReferenceTypeId = ReferenceTypes.Organizes;
        v.DataType = DataTypeIds.Double;
        v.ValueRank = ValueRanks.Scalar;
        v.AccessLevel = AccessLevels.CurrentRead;
        v.UserAccessLevel = AccessLevels.CurrentRead;
        v.EURange.Value = new Opc.Ua.Range(hi, lo);
        v.EngineeringUnits.Value = new EUInformation(unit, unit, "http://www.opcfoundation.org/UA/units/un/cefact");
        v.StatusCode = StatusCodes.Good;
        v.Timestamp = DateTime.UtcNow;
        parent.AddChild(v);
        _tags.Add(new SimTag(v, t => Math.Round(next(t), 3)));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer?.Dispose();
        base.Dispose(disposing);
    }

    private sealed record SimTag(BaseVariableState Node, Func<long, object> Next);
}
