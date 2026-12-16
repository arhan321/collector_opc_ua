# Optional project library module: rms.collector.named
# Read-only loader for Desktop v2. No SQL dependency and no numeric robot ID.
import re
from java.lang import Exception as JavaException
from java.time import OffsetDateTime
from java.util import UUID

OPC_SERVER = 'RMS YMConnect'
NAMESPACE_URI = 'urn:adm:rms:ymconnect:opcua'


def read(robot_name, controller_ip, max_age_ms=15000):
    """Return one validated REAL snapshot by robot name + expected IP, or fail.

    The expected IP must come from the approved robot registry. Do not discard
    a mismatch or fall back to a numeric path / demo / another robot.
    """
    name = unicode(robot_name).strip()
    ip = unicode(controller_ip).strip()
    if not re.match(r'^[A-Za-z][A-Za-z0-9_.-]{0,63}$', name):
        raise ValueError('Nama robot tidak valid.')
    if max_age_ms < 1000 or max_age_ms > 3600000:
        raise ValueError('max_age_ms harus 1000..3600000.')
    namespace = system.opc.readValues(OPC_SERVER, ['ns=0;i=2255'])[0]
    if not namespace.quality.isGood():
        raise ValueError('Namespace OPC tidak terbaca.')
    uris = [unicode(value) for value in namespace.value]
    if NAMESPACE_URI not in uris:
        raise ValueError('Namespace collector RMS tidak ditemukan.')
    prefix = 'ns=%d;s=RMS/Robots/%s/' % (uris.index(NAMESPACE_URI), name.upper())
    keys = ['RobotName', 'IpAddress', 'Group', 'Simulated', 'IdentityBasis', 'Telemetry/SnapshotJson']
    values = system.opc.readValues(OPC_SERVER, [prefix + key for key in keys])
    if len(values) != len(keys) or any(not value.quality.isGood() for value in values):
        raise ValueError('Pembacaan robot belum Good; periksa read status, koneksi dan timestamp.')
    if unicode(values[0].value).upper() != name.upper() or unicode(values[1].value) != ip or unicode(values[2].value) != 'R1':
        raise ValueError('Nama/IP/group OPC berbeda dari robot yang diminta.')
    if values[3].value != False or unicode(values[4].value) != 'robot_name+controller_ip':
        raise ValueError('Loader memerlukan sumber REAL Desktop berdasarkan nama/IP.')
    payload = system.util.jsonDecode(unicode(values[5].value))
    metadata = payload.get('raw_payload') or {}
    if unicode(payload.get('robot_name', '')).upper() != name.upper() or unicode(payload.get('controller_ip')) != ip:
        raise ValueError('Identitas payload berbeda dari robot yang diminta.')
    if (metadata.get('simulated') != False or metadata.get('group') != 'R1' or
            payload.get('torque_unit') != 'percent' or payload.get('torque_representation') != 'absolute_magnitude' or
            metadata.get('torque_unit') != 'percent' or metadata.get('torque_representation') != 'absolute_magnitude'):
        raise ValueError('Marker sumber/group/unit tidak sesuai.')
    UUID.fromString(unicode(payload.get('collector_session_id')))
    if long(payload.get('sequence', -1)) < 0:
        raise ValueError('Sequence tidak valid.')
    try:
        at = OffsetDateTime.parse(unicode(payload.get('torque_sampled_at') or payload.get('sampled_at'))).toInstant().toEpochMilli()
    except (Exception, JavaException):
        raise ValueError('Timestamp torque tidak valid.')
    now = system.date.toMillis(system.date.now())
    if at < now - max_age_ms or at > now + 5000:
        raise ValueError('Sampel basi atau jam collector tidak sinkron.')
    if payload.get('torque_ok') != True:
        raise ValueError('Pembacaan torque gagal.')
    return payload
