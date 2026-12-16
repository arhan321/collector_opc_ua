# Run the whole file in Ignition Designer Script Console, with collector v2.2 running.
# Creates a NEW folder; no SQL writes, controller writes or existing-tag replacement.
import re

OPC_SERVER = 'RMS YMConnect'
PROVIDER = '[default]'
ROOT_FOLDER = 'RMS_SERVO_V22'
NAMESPACE_URI = 'urn:adm:rms:ymconnect:opcua'
AXES = ('S', 'L', 'U', 'R', 'B', 'T')


def definitions():
    fields = [('RobotName', 'String'), ('IpAddress', 'String'), ('Group', 'String'),
              ('Simulated', 'Boolean'), ('Connected', 'Boolean'),
              ('ServoMonitor/Torque/ReadOk', 'Boolean'),
              ('ServoMonitor/Torque/SampledAtUtc', 'DateTime'),
              ('ServoMonitor/Torque/Unit', 'String'), ('ServoMonitor/Torque/Source', 'String')]
    fields += [('ServoMonitor/Torque/' + axis, 'Float8') for axis in AXES]
    root = 'ServoMonitor/EachAxisLevel/'
    fields += [(root + key, kind) for key, kind in (
        ('ReadOk', 'Boolean'), ('SampledAtUtc', 'DateTime'), ('SourceStatus', 'String'),
        ('Message', 'String'), ('LevelContext', 'String'), ('SourceReference', 'String'),
        ('MappingVerified', 'Boolean'), ('FunctionEnabled', 'Boolean'),
        ('CurrentThresholdVerified', 'Boolean'), ('TorqueThresholdCompatible', 'Boolean'),
        ('ConditionNumber', 'Int4'), ('SnapshotJson', 'String'))]
    for metric in ('MaxDisturbance', 'DetectLevel'):
        fields += [(root + metric + '/Unit', 'String'), (root + metric + '/ReadOk', 'Boolean')]
        fields += [(root + metric + '/' + axis, 'Float8') for axis in AXES]
    return fields


def add_tag(root, path, tag):
    parts = path.split('/')
    for part in parts[:-1]:
        matches = [item for item in root['tags'] if item['name'] == part]
        if not matches:
            root['tags'].append(dict(name=part, tagType='Folder', tags=[]))
        root = next(item for item in root['tags'] if item['name'] == part)
    root['tags'].append(dict(tag, name=parts[-1]))


def install():
    destination = PROVIDER + ROOT_FOLDER
    if system.tag.exists(destination):
        raise ValueError(destination + ' already exists. Choose a new ROOT_FOLDER; existing tags are not replaced.')
    namespace = system.opc.readValues(OPC_SERVER, ['ns=0;i=2255'])[0]
    if not namespace.quality.isGood():
        raise ValueError('Namespace array is not Good.')
    uris = [unicode(x) for x in namespace.value]
    if NAMESPACE_URI not in uris:
        raise ValueError('Collector namespace is missing.')
    prefix = 'ns=%d;s=RMS/Robots/' % uris.index(NAMESPACE_URI)
    root = dict(name=ROOT_FOLDER, tagType='Folder', tags=[])
    robot_folder = dict(name='Robots', tagType='Folder', tags=[])
    root['tags'].append(robot_folder)
    seen = set()
    for item in system.opc.browseServer(OPC_SERVER, prefix[:-1]):
        name = unicode(item.getDisplayName()).upper()
        if not re.match(r'^[A-Z][A-Z0-9_.-]{0,63}$', name) or name in seen:
            raise ValueError('Expected a unique named Desktop robot: ' + name)
        values = system.opc.readValues(OPC_SERVER, [prefix + name + '/' + key for key in
            ('RobotName', 'IpAddress', 'Group', 'Simulated', 'ServoMonitor/EachAxisLevel/SourceStatus')])
        if len(values) != 5 or not all(v.quality.isGood() for v in values):
            raise ValueError('Start collector v2.2 in REAL mode and check the selected OPC connection.')
        if values[3].value != False or unicode(values[0].value).upper() != name or unicode(values[2].value) != 'R1':
            raise ValueError('Wrong robot identity or simulated source: ' + name)
        seen.add(name)
        robot = dict(name=name, tagType='Folder', tags=[])
        for path, datatype in definitions():
            add_tag(robot, path, dict(tagType='AtomicTag', valueSource='opc', dataType=datatype,
                opcServer=OPC_SERVER, opcItemPath=prefix + name + '/' + path))
        robot_folder['tags'].append(robot)
    if not 1 <= len(seen) <= 8:
        raise ValueError('Expected 1..8 named robots.')
    result = system.tag.configure(PROVIDER, [root], 'a')
    if not result or any(not code.isGood() for code in result):
        raise ValueError('Tag import failed: ' + unicode(result))
    print('Created %s for %d robots. Missing mappings correctly show Bad/null numeric values.' % (destination, len(seen)))


install()
