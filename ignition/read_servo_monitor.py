"""Optional Project Library rms.collector.servo_monitor; reads a real named source.

No SQL/tag writes, fallback values, threshold conversion or controller commands.
"""
import math
import re
from java.time import OffsetDateTime

OPC_SERVER = 'RMS YMConnect'
NAMESPACE_URI = 'urn:adm:rms:ymconnect:opcua'
AXES = ('S', 'L', 'U', 'R', 'B', 'T')


def finite(value):
    if value is None or isinstance(value, bool):
        return None
    number = float(value)
    return None if math.isnan(number) or math.isinf(number) else number


def read(robot_code, controller_ip, max_age_ms=15000):
    code = unicode(robot_code).upper()
    if not re.match(r'^[A-Z][A-Z0-9_.-]{0,63}$', code):
        raise ValueError('Invalid robot code.')
    namespace = system.opc.readValues(OPC_SERVER, ['ns=0;i=2255'])[0]
    if not namespace.quality.isGood():
        raise ValueError('OPC namespace is unavailable.')
    uris = [unicode(x) for x in namespace.value]
    if NAMESPACE_URI not in uris:
        raise ValueError('RMS namespace is missing.')
    prefix = 'ns=%d;s=RMS/Robots/%s/' % (uris.index(NAMESPACE_URI), code)
    values = system.opc.readValues(OPC_SERVER, [prefix + key for key in
        ('RobotName', 'IpAddress', 'Group', 'Simulated', 'ServoMonitor/EachAxisLevel/SnapshotJson')])
    if len(values) != 5 or not all(v.quality.isGood() for v in values):
        raise ValueError('Servo monitor diagnostic envelope is not Good; check collector v2.2 and freshness.')
    if (unicode(values[0].value).upper() != code or unicode(values[1].value) != unicode(controller_ip)
            or unicode(values[2].value) != 'R1' or values[3].value != False):
        raise ValueError('Robot identity differs or OPC source is simulated.')
    raw = system.util.jsonDecode(unicode(values[4].value))
    if (raw.get('schema_version') != 1 or raw.get('metric') != 'shock_detection_each_axis_level'
            or raw.get('simulated') != False or unicode(raw.get('robot_name')).upper() != code
            or unicode(raw.get('controller_ip')) != unicode(controller_ip) or raw.get('control_group') != 'R1'):
        raise ValueError('Servo monitor snapshot identity/schema differs.')
    at = long(OffsetDateTime.parse(unicode(raw['sampled_at'])).toInstant().toEpochMilli())
    now = system.date.toMillis(system.date.now())
    if not -5000 <= now - at <= long(max_age_ms):
        raise ValueError('Servo monitor snapshot is stale or has an invalid clock.')
    rows = []
    for axis in AXES:
        max_read = (raw.get('max_disturbance_reads') or {}).get(axis) or {}
        detect_read = (raw.get('detect_level_reads') or {}).get(axis) or {}
        max_value = finite(max_read.get('value')) if raw.get('mapping_verified') is True and max_read.get('read_ok') is True else None
        detect_value = finite(detect_read.get('value')) if raw.get('mapping_verified') is True and detect_read.get('read_ok') is True else None
        upper = 500 if raw.get('level_context') == 'condition_file' else 2147483647
        if max_value is not None and max_value < 0 or detect_value is not None and not 1 <= detect_value <= upper:
            raise ValueError('Invalid disturbance/detect value on axis ' + axis)
        rows.append(dict(axis=axis, maxDisturbance=max_value, detectLevel=detect_value))
    return dict(sourceStatus=raw['source_status'], message=raw['message'], rows=rows,
        readOk=raw.get('read_ok') is True, levelContext=raw.get('level_context'),
        conditionNumber=raw.get('condition_number'), functionEnabled=raw.get('function_enabled'),
        currentThresholdVerified=raw.get('current_threshold_verified') is True, sampledAt=at, raw=raw)
