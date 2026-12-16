# Run in Ignition 8.1/8.3 Designer Script Console after starting Desktop v2 in REAL mode.
# Creates live core OPC tags; does not enable history or write to OPC/SQL.
# Identity/home configuration belongs to the approved robot master, not mock data.
import re

OPC_SERVER = "RMS YMConnect"
PROVIDER = "[default]"
ROOT_FOLDER = "RMS_NAMED"
CORE_TAG_DEFINITIONS = [
    ('RobotName', 'String'),
    ('IdentityBasis', 'String'),
    ('IpAddress', 'String'),
    ('Group', 'String'),
    ('Simulated', 'Boolean'),
    ('Connected', 'Boolean'),
    ('HasFreshTelemetry', 'Boolean'),
    ('ConnectionMessage', 'String'),
    ('Telemetry/ReadOk', 'Boolean'),
    ('Telemetry/SampledAtUtc', 'DateTime'),
    ('Status/ReadOk', 'Boolean'),
    ('Status/SampledAtUtc', 'DateTime'),
    ('Job/ReadOk', 'Boolean'),
    ('Job/SampledAtUtc', 'DateTime'),
    ('Operating/ReadOk', 'Boolean'),
    ('Operating/SampledAtUtc', 'DateTime'),
    ('Alarms/ReadOk', 'Boolean'),
    ('Alarms/SampledAtUtc', 'DateTime'),
    ('IO/ReadOk', 'Boolean'),
    ('IO/SampledAtUtc', 'DateTime'),
    ('System/ReadOk', 'Boolean'),
    ('System/SampledAtUtc', 'DateTime'),
    ('Telemetry/SessionId', 'String'),
    ('Telemetry/Sequence', 'Int8'),
    ('Telemetry/SnapshotJson', 'String'),
    ('Telemetry/Torque/Unit', 'String'),
    ('Telemetry/Torque/ReadOk', 'Boolean'),
    ('Telemetry/Torque/StatusCode', 'Int4'),
    ('Telemetry/Torque/S', 'Float8'),
    ('Telemetry/Torque/L', 'Float8'),
    ('Telemetry/Torque/U', 'Float8'),
    ('Telemetry/Torque/R', 'Float8'),
    ('Telemetry/Torque/B', 'Float8'),
    ('Telemetry/Torque/T', 'Float8'),
    ('Telemetry/Pulse/Unit', 'String'),
    ('Telemetry/Pulse/ReadOk', 'Boolean'),
    ('Telemetry/Pulse/StatusCode', 'Int4'),
    ('Telemetry/Pulse/S', 'Float8'),
    ('Telemetry/Pulse/L', 'Float8'),
    ('Telemetry/Pulse/U', 'Float8'),
    ('Telemetry/Pulse/R', 'Float8'),
    ('Telemetry/Pulse/B', 'Float8'),
    ('Telemetry/Pulse/T', 'Float8'),
    ('Status/Running', 'Boolean'),
    ('Status/ServoOn', 'Boolean'),
    ('Status/Alarming', 'Boolean'),
    ('Status/Hold', 'Boolean'),
    ('Status/Error', 'Boolean'),
    ('Status/ControlMode', 'String'),
    ('Status/CycleMode', 'String'),
    ('Job/Name', 'String'),
    ('Job/Line', 'Int4'),
    ('Job/Step', 'Int4'),
    ('Job/SpeedOverridePercent', 'Float8'),
    ('Job/ReadAtUtc', 'DateTime'),
    ('Job/ReadStatus', 'String'),
    ('Job/Task', 'String'),
    ('Job/OemDiagnosisAvailable', 'Boolean'),
    ('Operating/ControllerOnTime/Seconds', 'Int8'),
    ('Operating/ControllerOnTime/Hours', 'Float8'),
    ('Operating/ControllerOnTime/ReadOk', 'Boolean'),
    ('Operating/ServoPowerOnTimeRobot/Seconds', 'Int8'),
    ('Operating/ServoPowerOnTimeRobot/Hours', 'Float8'),
    ('Operating/ServoPowerOnTimeRobot/ReadOk', 'Boolean'),
    ('Operating/PlayBackTimeRobot/Seconds', 'Int8'),
    ('Operating/PlayBackTimeRobot/Hours', 'Float8'),
    ('Operating/PlayBackTimeRobot/ReadOk', 'Boolean'),
    ('Operating/MovingTimeRobot/Seconds', 'Int8'),
    ('Operating/MovingTimeRobot/Hours', 'Float8'),
    ('Operating/MovingTimeRobot/ReadOk', 'Boolean'),
    ('Alarms/ActiveCount', 'Int4'),
    ('Alarms/ActiveJson', 'String'),
    ('Alarms/HistoryJson', 'String'),
    ('Alarms/HistoryReadOk', 'Boolean'),
    ('IO/Json', 'String'),
    ('System/Json', 'String'),
]


def node_id(element):
    value = element.getNodeId()
    if hasattr(value, "getNodeId"):
        value = value.getNodeId()
    return str(value)


def discover_namespace():
    queue = [("", 0)]
    seen = set()
    while queue:
        current, depth = queue.pop(0)
        if current in seen:
            continue
        seen.add(current)
        for item in system.opc.browseServer(OPC_SERVER, current):
            item_id = node_id(item)
            display = str(item.getDisplayName())
            if display == "RMS" and item_id.endswith(";s=RMS"):
                match = re.search(r"(?:^|;)ns=(\d+)", item_id)
                if not match:
                    raise ValueError("Cannot determine RMS namespace from " + item_id)
                return int(match.group(1))
            if depth < 3 and display in ("Objects", "Root"):
                queue.append((item_id, depth + 1))
    raise ValueError("RMS root not found. Check OPC connection name and collector status.")


def add_tag(root, path, config):
    parent = root
    parts = path.split("/")
    for name in parts[:-1]:
        matches = [item for item in parent["tags"] if item["name"] == name]
        if matches:
            parent = matches[0]
        else:
            folder = {"name": name, "tagType": "Folder", "tags": []}
            parent["tags"].append(folder)
            parent = folder
    config["name"] = parts[-1]
    parent["tags"].append(config)


def install_rms_named_tags():
    destination = PROVIDER + ROOT_FOLDER
    if system.tag.exists(destination):
        raise ValueError(destination + " already exists. Change ROOT_FOLDER to avoid overwriting existing tags.")
    namespace = discover_namespace()
    prefix = "ns=%d;s=RMS/Robots/" % namespace
    robots = system.opc.browseServer(OPC_SERVER, "ns=%d;s=RMS/Robots" % namespace)
    names = []
    for item in robots:
        name = str(item.getDisplayName())
        if not re.match(r"^[A-Za-z][A-Za-z0-9_.-]{0,63}$", name):
            raise ValueError("Expected Desktop named robots; found legacy/invalid name: " + name)
        if node_id(item) != prefix + name.upper():
            raise ValueError("Robot name does not match OPC path: " + node_id(item))
        names.append(name)
    if not names or len(names) > 8 or len(set(name.upper() for name in names)) != len(names):
        raise ValueError("Expected 1-8 unique named robots; received %s" % names)
    for name in names:
        identity = system.opc.readValues(OPC_SERVER, [prefix + name.upper() + "/" + key
                                                   for key in ("RobotName", "IpAddress", "Simulated", "IdentityBasis")])
        if len(identity) != 4 or any(not value.quality.isGood() for value in identity):
            raise ValueError("Identity unavailable for " + name)
        if str(identity[0].value) != name or identity[2].value != False or str(identity[3].value) != "robot_name+controller_ip":
            raise ValueError("Importer requires REAL named identity for " + name + ". No tags were created.")
    root = {"name": ROOT_FOLDER, "tagType": "Folder", "tags": []}
    count = 0
    for name in sorted(names, key=lambda value: value.upper()):
        definitions = list(CORE_TAG_DEFINITIONS)
        # IO addresses may differ per controller. Import only bytes that exist.
        for item in system.opc.browseServer(OPC_SERVER, prefix + name.upper() + "/IO"):
            io_name = str(item.getDisplayName())
            if re.match(r"^Byte[0-9]+$", io_name):
                definitions.append(("IO/" + io_name, "Int4"))
        if len(set(path for path, datatype in definitions)) != len(definitions):
            raise ValueError("Duplicate OPC paths for robot %s" % name)
        for relative_path, datatype in definitions:
            add_tag(root, "Robots/%s/%s" % (name.upper(), relative_path), {
                "tagType": "AtomicTag", "valueSource": "opc", "dataType": datatype,
                "opcServer": OPC_SERVER, "opcItemPath": prefix + name.upper() + "/" + relative_path,
                "historyEnabled": False, "tooltip": "RMS real collector robot %s" % name
            })
            count += 1
    results = system.tag.configure(PROVIDER, [root], "a")
    if not results or any(not quality.isGood() for quality in results):
        raise RuntimeError("Ignition rejected tag configuration: %s" % list(results))
    print("Created %d core OPC tags for real robot names %s under %s" % (count, names, destination))
    print("Namespace index discovered from server: %d" % namespace)
    print("Check Connected, HasFreshTelemetry, ReadOk and value quality before using measurements.")
    return count


if not globals().get("RMS_IMPORT_LIBRARY_MODE", False):
    install_rms_named_tags()
