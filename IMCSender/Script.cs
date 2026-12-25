const string Version = "1.1.2";

// IMCSender: broadcast or unicast a position, WeaponCore locked target, sender position or stop.
// unicast accepts a numeric IGC address or a name in CustomData [Aliases].
// broadcast X Y Z radius hold|combat|guard
// broadcast locked radius hold|combat|guard
// broadcast me radius hold|combat|guard
// unicast address X Y Z radius hold|combat|guard
// unicast address locked radius hold|combat|guard
// unicast address me radius hold|combat|guard
// multicast fleet X Y Z|locked|me radius hold|combat|guard
// broadcast stop | unicast address stop | multicast fleet stop
// broadcast | unicast address | multicast fleet  weapons on|off
const string Tag = "IMCCombatAI";
const string AliasSection = "Aliases";
const string SenderSection = "IMCCombatAI.Sender";
readonly MyIni settings = new MyIni();
bool initialized;

class FleetMember
{
    public long Address;
    public Vector3D Offset;
}

public Program()
{
    Runtime.UpdateFrequency = UpdateFrequency.Once;
}

void Initialize()
{
    if (!settings.TryParse(Me.CustomData)) return;
    bool changed = false;
    if (!settings.ContainsSection(AliasSection)) settings.AddSection(AliasSection);
    if (string.IsNullOrEmpty(settings.GetSectionComment(AliasSection)))
    {
        settings.SetSectionComment(AliasSection, "Map each alias to the receiver PB's generated Address. Replace the sample numbers.");
        changed = true;
    }
    if (!settings.ContainsKey(SenderSection, "Offset"))
    {
        settings.Set(SenderSection, "Offset", "0 0 0");
        changed = true;
    }
    if (string.IsNullOrEmpty(settings.GetComment(SenderSection, "Offset")))
    {
        settings.SetComment(SenderSection, "Offset", "Sender-grid meters for me orders: right, up, backward.");
        changed = true;
    }
    if (string.IsNullOrEmpty(settings.EndComment) && !settings.ContainsSection("Fleet.Ships") &&
        !settings.ContainsKey(AliasSection, "Ship1") && !settings.ContainsKey(AliasSection, "Ship2"))
    {
        settings.EndComment = "Example: move these two aliases under [Aliases] and use real receiver addresses.\n" +
            "Ship1=95044325539821961\nShip2=76288906331760624\n\n" +
            "Uncomment the fleet and formation below to use multicast Ships me 25 guard.\n" +
            "[Fleet.Ships]\nMembers=Ship1,Ship2\n\n" +
            "Unique offsets in meters: right, up, backward for hold and guard. Combat uses approach axes.\n" +
            "[Formation.Ships]\nShip1=250 150 0\nShip2=-250 150 0";
        changed = true;
    }
    if (changed) Me.CustomData = settings.ToString();
}

public void Main(string argument, UpdateType source)
{
    Echo("IMCSender v" + Version);
    if (!initialized)
    {
        Initialize();
        initialized = true;
        Runtime.UpdateFrequency = UpdateFrequency.None;
        if (source == UpdateType.Once && string.IsNullOrWhiteSpace(argument)) return;
    }

    string[] args = argument.Split(new[]{' '}, StringSplitOptions.RemoveEmptyEntries);
    bool unicast = args.Length > 0 && args[0].Equals("unicast", StringComparison.OrdinalIgnoreCase);
    bool broadcast = args.Length > 0 && args[0].Equals("broadcast", StringComparison.OrdinalIgnoreCase);
    bool multicast = args.Length > 0 && args[0].Equals("multicast", StringComparison.OrdinalIgnoreCase);
    int offset = unicast || multicast ? 2 : 1;
    if ((!unicast && !broadcast && !multicast) || args.Length <= offset)
    {
        Usage();
        return;
    }
    long address = 0;
    if (unicast && !ResolveAddress(args[1], out address))
        return;

    if (args.Length == offset + 1 && args[offset].Equals("stop", StringComparison.OrdinalIgnoreCase))
    {
        if (multicast) SendFleetCommand(args[1], "stop");
        else Send(unicast, address, "stop", "Emergency stop");
        return;
    }

    if (args.Length == offset + 2 && args[offset].Equals("weapons", StringComparison.OrdinalIgnoreCase))
    {
        string state = args[offset + 1].ToLowerInvariant();
        if (state != "on" && state != "off") { Usage(); return; }
        string command = "weapons " + state;
        if (multicast) SendFleetCommand(args[1], command);
        else Send(unicast, address, command, command);
        return;
    }

    bool locked = args[offset].Equals("locked", StringComparison.OrdinalIgnoreCase);
    bool self = args[offset].Equals("me", StringComparison.OrdinalIgnoreCase);
    int radiusIndex = offset + (locked || self ? 1 : 3);
    double radius;
    if (args.Length != radiusIndex + 2 || !Number(args[radiusIndex], out radius) || radius <= 0)
    {
        Usage();
        return;
    }
    string action = args[radiusIndex + 1].ToLowerInvariant();
    if (action != "hold" && action != "combat" && action != "guard")
    {
        Echo("Expected hold, combat or guard.");
        return;
    }

    Vector3D position;
    if (locked)
    {
        if (!TryLockedPosition(out position)) return;
        Echo("Locked GPS " + position.ToString());
    }
    else if (self)
    {
        if (!TrySenderPosition(out position)) return;
        Echo("Sender GPS " + position.ToString());
    }
    else
    {
        double x, y, z;
        if (!Number(args[offset], out x) || !Number(args[offset + 1], out y) ||
            !Number(args[offset + 2], out z))
        {
            Echo("Invalid coordinates.");
            return;
        }
        position = new Vector3D(x, y, z);
    }
    bool combat = action == "combat";
    if (multicast) SendFleet(args[1], position, radius, combat, action == "guard");
    else if (action == "guard") Send(unicast, address, new MyTuple<Vector3D, double>(position, radius), "Guard");
    else Send(unicast, address, new MyTuple<Vector3D, double, bool>(position, radius, combat), "Order");
}

bool ResolveAddress(string name, out long address)
{
    return ResolveAddress(name, settings.TryParse(Me.CustomData), out address);
}

bool ResolveAddress(string name, bool parsed, out long address)
{
    address = 0;
    if (parsed && settings.ContainsKey(AliasSection, name))
    {
        if (long.TryParse(settings.Get(AliasSection, name).ToString(), out address) && address > 0)
            return true;
        Echo("Invalid address for alias " + name);
        return false;
    }
    if (long.TryParse(name, out address) && address > 0) return true;
    Echo(parsed ? "Unknown address or alias: " + name : "Invalid alias CustomData.");
    return false;
}

bool ReadFleet(string name, bool requireOffsets, List<FleetMember> members)
{
    if (!settings.TryParse(Me.CustomData))
    {
        Echo("Invalid sender CustomData.");
        return false;
    }
    string[] names = settings.Get("Fleet." + name, "Members").ToString("")
        .Split(new[]{','}, StringSplitOptions.RemoveEmptyEntries);
    if (names.Length == 0)
    {
        Echo("Unknown or empty fleet: " + name);
        return false;
    }
    var addresses = new HashSet<long>();
    var offsets = new HashSet<Vector3D>();
    foreach (string value in names)
    {
        string alias = value.Trim();
        long address;
        if (!ResolveAddress(alias, true, out address)) return false;
        if (!addresses.Add(address))
        {
            Echo("Duplicate fleet address: " + alias);
            return false;
        }
        Vector3D local = Vector3D.Zero;
        if (requireOffsets && !TryVector(settings.Get("Formation." + name, alias).ToString(""), out local))
        {
            Echo("Missing or invalid formation offset: " + alias);
            return false;
        }
        if (requireOffsets && !offsets.Add(local))
        {
            Echo("Duplicate formation offset: " + alias);
            return false;
        }
        members.Add(new FleetMember { Address = address, Offset = local });
    }
    return true;
}

void SendFleet(string name, Vector3D position, double radius, bool combat, bool guard)
{
    var members = new List<FleetMember>();
    if (!ReadFleet(name, true, members)) return;
    MatrixD grid = Me.CubeGrid.WorldMatrix;
    Vector3D forward = position - Me.GetPosition();
    forward = forward.LengthSquared() > 0.000001 ? Vector3D.Normalize(forward) : grid.Forward;
    Vector3D up = grid.Up - forward * Vector3D.Dot(grid.Up, forward);
    if (up.LengthSquared() < 0.000001)
        up = grid.Right - forward * Vector3D.Dot(grid.Right, forward);
    up = Vector3D.Normalize(up);
    Vector3D right = Vector3D.Cross(forward, up);
    double maxOffset = 0;
    foreach (var member in members) maxOffset = Math.Max(maxOffset, member.Offset.Length());
    double scale = maxOffset > radius * 0.75 ? radius * 0.75 / maxOffset : 1;
    int sent = 0;
    foreach (var member in members)
    {
        bool success;
        if (combat)
        {
            // Orient formation slots relative to the approach direction.
            Vector3D approach = (right * member.Offset.X + up * member.Offset.Y - forward * member.Offset.Z) * scale;
            success = IGC.SendUnicastMessage(member.Address, Tag,
                new MyTuple<Vector3D, double, bool, Vector3D>(position, radius, true, approach));
        }
        else
        {
            Vector3D destination = position + Vector3D.TransformNormal(member.Offset, grid);
            success = guard ? IGC.SendUnicastMessage(member.Address, Tag, new MyTuple<Vector3D, double>(destination, radius))
                : IGC.SendUnicastMessage(member.Address, Tag,
                new MyTuple<Vector3D, double, bool>(destination, radius, false));
        }
        if (success) sent++;
    }
    Echo(name + ": " + sent + "/" + members.Count + " orders sent");
}

void SendFleetCommand(string name, string command)
{
    var members = new List<FleetMember>();
    if (!ReadFleet(name, false, members)) return;
    int sent = 0;
    foreach (var member in members)
        if (IGC.SendUnicastMessage(member.Address, Tag, command)) sent++;
    Echo(name + ": " + sent + "/" + members.Count + " " + command + " orders sent");
}

bool TryVector(string value, out Vector3D vector)
{
    vector = Vector3D.Zero;
    string[] components = value.Split(new[]{' '}, StringSplitOptions.RemoveEmptyEntries);
    double x, y, z;
    if (components.Length != 3 || !Number(components[0], out x) ||
        !Number(components[1], out y) || !Number(components[2], out z)) return false;
    vector = new Vector3D(x, y, z);
    return Finite(vector.LengthSquared());
}

bool TrySenderPosition(out Vector3D position)
{
    position = Vector3D.Zero;
    if (!settings.TryParse(Me.CustomData))
    {
        Echo("Invalid sender CustomData.");
        return false;
    }
    Vector3D local;
    if (!TryVector(settings.Get(SenderSection, "Offset").ToString("0 0 0"), out local))
    {
        Echo("Invalid Offset. Expected X Y Z in meters.");
        return false;
    }
    position = Me.GetPosition() + Vector3D.TransformNormal(local, Me.CubeGrid.WorldMatrix);
    return true;
}

bool TryLockedPosition(out Vector3D position)
{
    position = Vector3D.Zero;
    try
    {
        var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
        var api = property == null ? null : property.GetValue(Me);
        Delegate method;
        if (api == null || !api.TryGetValue("GetAiFocus", out method))
        {
            Echo("WeaponCore focus API unavailable.");
            return false;
        }
        var getFocus = method as Func<long, int, MyDetectedEntityInfo>;
        if (getFocus == null)
        {
            Echo("WeaponCore focus API incompatible.");
            return false;
        }
        MyDetectedEntityInfo focus = getFocus(Me.CubeGrid.EntityId, 0);
        if (focus.IsEmpty())
        {
            Echo("No WeaponCore target locked.");
            return false;
        }
        Vector3D gps = focus.Position;
        if (!Finite(gps.X) || !Finite(gps.Y) || !Finite(gps.Z))
        {
            Echo("Invalid target position.");
            return false;
        }
        position = new Vector3D(Math.Round(gps.X), Math.Round(gps.Y), Math.Round(gps.Z));
        return true;
    }
    catch (Exception e)
    {
        Echo("WeaponCore focus unavailable: " + e.Message);
        return false;
    }
}

void Send<T>(bool unicast, long address, T data, string description)
{
    if (unicast) Echo(IGC.SendUnicastMessage(address, Tag, data) ? description + " sent" : "Unreachable");
    else
    {
        IGC.SendBroadcastMessage(Tag, data, TransmissionDistance.TransmissionDistanceMax);
        Echo(description + " broadcast");
    }
}

bool Finite(double value)
{
    return !double.IsNaN(value) && !double.IsInfinity(value);
}

bool Number(string value, out double number)
{
    return double.TryParse(value, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out number) && Finite(number);
}

void Usage()
{
    Echo("broadcast X Y Z|locked|me radius hold|combat|guard\nunicast address X Y Z|locked|me radius hold|combat|guard\nmulticast fleet X Y Z|locked|me radius hold|combat|guard\nbroadcast stop\nunicast address stop\nmulticast fleet stop\nAll addressing modes also accept weapons on|off");
}
