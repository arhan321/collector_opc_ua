using System.Data;
using Microsoft.Data.SqlClient;

namespace RmsCollector.SqlRegistry;

internal sealed class SqlRobotRepository(DatabaseOptions options, string password) : ISqlRobotRepository
{
    private readonly string connectionString = options.ConnectionString(password);
    internal const string SelectRows = """
        SELECT r.id,r.controller_id,r.robot_code,r.name,r.model,c.ip_address,c.controller_code,c.model AS controller_model,
               r.control_group,r.axis_count,r.is_active,r.line_name,r.station_name,r.robot_group_id,r.updated_at
        FROM dbo.robots r {0} JOIN dbo.robot_controllers c {0} ON c.id=r.controller_id
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqlConnection(connectionString);
        try { await connection.OpenAsync(token).ConfigureAwait(false); return connection; }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }
    private static SqlCommand Command(SqlConnection connection, string sql, SqlTransaction? transaction = null) =>
        new(sql, connection, transaction) { CommandTimeout = 10 };

    private static SqlParameter Add(SqlCommand command, string name, SqlDbType type, object? value, int size = 0)
    {
        var parameter = size == 0 ? command.Parameters.Add(name, type) : command.Parameters.Add(name, type, size);
        parameter.Value = value ?? DBNull.Value;
        return parameter;
    }

    private static async Task RequireSchema(SqlConnection connection, CancellationToken token)
    {
        using var command = Command(connection, """
            SELECT DB_NAME() AS database_name,
              OBJECT_ID(N'dbo.robots',N'U') AS robots_id, OBJECT_ID(N'dbo.robot_controllers',N'U') AS controllers_id,
              OBJECT_ID(N'dbo.robot_groups',N'U') AS groups_id;
            """);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false) || !reader.GetString(0).Equals("rms", StringComparison.OrdinalIgnoreCase) ||
            reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
            throw new InvalidDataException("Koneksi harus menuju database rms dengan tabel robots, robot_controllers dan robot_groups. Schema tidak dibuat otomatis.");
    }

    private static SqlRobotRow Row(SqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? "" : reader.GetString(5),
        reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetInt16(9), reader.GetBoolean(10),
        reader.IsDBNull(11) ? null : reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetInt64(13), reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14));

    public async Task<SqlMasterSnapshot> LoadAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await RequireSchema(connection, token).ConfigureAwait(false);
        using (var integrity = Command(connection, """
            SELECT COUNT_BIG(*) FROM dbo.robots r LEFT JOIN dbo.robot_controllers c ON c.id=r.controller_id WHERE c.id IS NULL
            """))
            if ((long)(await integrity.ExecuteScalarAsync(token).ConfigureAwait(false))! != 0)
                throw new InvalidDataException("Master SQL memiliki robot tanpa controller yang sesuai. Minta pemilik master memperbaiki relasinya; collector tidak menebak pasangan ID.");
        var rows = new List<SqlRobotRow>();
        using (var command = Command(connection, string.Format(System.Globalization.CultureInfo.InvariantCulture, SelectRows, "") + " ORDER BY r.robot_code,r.id"))
        using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (rows.Count >= 5000) throw new InvalidDataException("Daftar master melebihi 5000 robot; batasi scope sebelum digunakan pada pilot.");
                rows.Add(Row(reader));
            }
        }
        var groups = new List<SqlGroup>();
        using (var command = Command(connection, "SELECT id,name FROM dbo.robot_groups ORDER BY sort_order,name,id"))
        using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) groups.Add(new(reader.GetInt64(0), reader.GetString(1)));
        using var permissions = Command(connection, """
            SELECT CASE WHEN
                HAS_PERMS_BY_NAME(N'dbo.robots',N'OBJECT',N'INSERT')=1 AND
                HAS_PERMS_BY_NAME(N'dbo.robots',N'OBJECT',N'UPDATE')=1 AND
                HAS_PERMS_BY_NAME(N'dbo.robot_controllers',N'OBJECT',N'INSERT')=1 THEN 1 ELSE 0 END
            """);
        bool canWrite = Convert.ToInt32(await permissions.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
        return new(rows.ToArray(), groups.ToArray(), canWrite);
    }

    private static async Task<SqlRobotRow> Locked(SqlConnection connection, SqlTransaction transaction, long key, CancellationToken token)
    {
        using var command = Command(connection, string.Format(System.Globalization.CultureInfo.InvariantCulture, SelectRows, "WITH (UPDLOCK,HOLDLOCK)") + " WHERE r.id=@key", transaction);
        Add(command, "@key", SqlDbType.BigInt, key);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new InvalidOperationException("Robot sudah dihapus/berubah di SQL. Muat ulang daftar.");
        return Row(reader);
    }

    private static async Task ValidateUnique(SqlConnection connection, SqlTransaction transaction, SqlRobotEdit edit, long? except, CancellationToken token)
    {
        using var command = Command(connection, """
            SELECT COUNT_BIG(*) FROM dbo.robots r WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.robot_controllers c WITH (UPDLOCK,HOLDLOCK) ON c.id=r.controller_id
            WHERE (@except IS NULL OR r.id<>@except) AND
             (LTRIM(RTRIM(r.robot_code)) COLLATE Latin1_General_100_CI_AS=@code OR (LTRIM(RTRIM(c.ip_address))=@ip AND r.control_group=N'R1'))
            """, transaction);
        Add(command, "@except", SqlDbType.BigInt, except);
        Add(command, "@code", SqlDbType.NVarChar, edit.RobotCode.ToUpperInvariant(), 80);
        Add(command, "@ip", SqlDbType.NVarChar, edit.Ip, 45);
        if ((long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))! != 0)
            throw new InvalidDataException("Nama/kode robot atau IP R1 sudah dipakai record SQL lain, termasuk yang diarsipkan. Muat dan edit record yang benar; jangan membuat duplikat.");
        if (edit.RobotGroupKey is long group)
        {
            using var groupCheck = Command(connection, "SELECT COUNT_BIG(*) FROM dbo.robot_groups WITH (HOLDLOCK) WHERE id=@group", transaction);
            Add(groupCheck, "@group", SqlDbType.BigInt, group);
            if ((long)(await groupCheck.ExecuteScalarAsync(token).ConfigureAwait(false))! != 1) throw new InvalidDataException("Group robot tidak ditemukan lagi di SQL.");
        }
    }

    private static async Task<long> ControllerForIp(SqlConnection connection, SqlTransaction transaction, SqlRobotEdit edit, CancellationToken token)
    {
        using (var command = Command(connection, "SELECT id FROM dbo.robot_controllers WITH (UPDLOCK,HOLDLOCK) WHERE LTRIM(RTRIM(ip_address))=@ip", transaction))
        {
            Add(command, "@ip", SqlDbType.NVarChar, edit.Ip, 45);
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                long key = reader.GetInt64(0);
                if (await reader.ReadAsync(token).ConfigureAwait(false)) throw new InvalidDataException("IP ambigu: ada lebih dari satu controller SQL dengan IP tersebut. Rapikan master dahulu.");
                return key;
            }
        }
        string code = "CTRL_" + edit.Ip.Replace('.', '_') + "_" + Guid.NewGuid().ToString("N")[..8];
        using var insert = Command(connection, """
            INSERT dbo.robot_controllers(controller_code,model,ip_address,connection_status,network_verification_status,created_at,updated_at)
            OUTPUT INSERTED.id
            VALUES(@code,@model,@ip,N'unknown',N'not_verified',SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
            """, transaction);
        Add(insert, "@code", SqlDbType.NVarChar, code, 80);
        Add(insert, "@model", SqlDbType.NVarChar, edit.NewControllerModel, 80);
        Add(insert, "@ip", SqlDbType.NVarChar, edit.Ip, 45);
        return (long)(await insert.ExecuteScalarAsync(token).ConfigureAwait(false))!;
    }

    private async Task<SqlRobotRow> SaveAsync(SqlRobotRow? original, SqlRobotEdit proposed, CancellationToken token)
    {
        var edit = SqlRegistryRules.Validate(proposed);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await RequireSchema(connection, token).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        if (original is not null)
        {
            var locked = await Locked(connection, transaction, original.RobotKey, token).ConfigureAwait(false);
            SqlRegistryRules.RequireUnchanged(original, locked);
            if (locked.ControlGroup != "R1" || locked.AxisCount != 6) throw new InvalidOperationException("Editor pilot hanya mendukung R1 / 6 axis.");
        }
        await ValidateUnique(connection, transaction, edit, original?.RobotKey, token).ConfigureAwait(false);
        long controller = await ControllerForIp(connection, transaction, edit, token).ConfigureAwait(false);
        string sql = original is null ? """
            INSERT dbo.robots(controller_id,robot_code,name,model,control_group,axis_count,line_name,station_name,is_active,robot_group_id,created_at,updated_at)
            OUTPUT INSERTED.id
            VALUES(@controller,@code,@name,@model,N'R1',6,@line,@station,@active,@group,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
            """ : """
            UPDATE dbo.robots SET controller_id=@controller,robot_code=@code,name=@name,model=@model,
              line_name=@line,station_name=@station,is_active=@active,robot_group_id=@group,updated_at=SYSDATETIMEOFFSET()
            OUTPUT INSERTED.id WHERE id=@key;
            """;
        using var command = Command(connection, sql, transaction);
        Add(command, "@controller", SqlDbType.BigInt, controller); Add(command, "@code", SqlDbType.NVarChar, edit.RobotCode, 80);
        Add(command, "@name", SqlDbType.NVarChar, edit.DisplayName, 150); Add(command, "@model", SqlDbType.NVarChar, edit.Model, 80);
        Add(command, "@line", SqlDbType.NVarChar, edit.Line, 100); Add(command, "@station", SqlDbType.NVarChar, edit.Station, 100);
        Add(command, "@active", SqlDbType.Bit, edit.IsActive); Add(command, "@group", SqlDbType.BigInt, edit.RobotGroupKey);
        if (original is not null) Add(command, "@key", SqlDbType.BigInt, original.RobotKey);
        long key = (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        var result = await Locked(connection, transaction, key, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return result;
    }

    public Task<SqlRobotRow> CreateAsync(SqlRobotEdit edit, CancellationToken token = default) => SaveAsync(null, edit, token);
    public Task<SqlRobotRow> UpdateAsync(SqlRobotRow original, SqlRobotEdit edit, CancellationToken token = default) => SaveAsync(original, edit, token);

    public async Task ArchiveAsync(SqlRobotRow original, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await RequireSchema(connection, token).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        SqlRegistryRules.RequireUnchanged(original, await Locked(connection, transaction, original.RobotKey, token).ConfigureAwait(false));
        using var command = Command(connection, "UPDATE dbo.robots SET is_active=0,updated_at=SYSDATETIMEOFFSET() WHERE id=@key", transaction);
        Add(command, "@key", SqlDbType.BigInt, original.RobotKey);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new InvalidOperationException("Arsip robot tidak tersimpan.");
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }
}
