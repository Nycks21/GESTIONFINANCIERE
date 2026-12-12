using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Caching;
using System.Xml;

public enum DatabaseConnectionStatus
{
    Connected,
    MissingConfiguration,
    InvalidConfiguration,
    Unavailable,
    AccessDenied,
    IncompatibleSchema,
    SecureStorageUnavailable
}

public sealed class DatabaseHealth
{
    public DatabaseConnectionStatus Status { get; private set; }

    public DatabaseHealth(DatabaseConnectionStatus status)
    {
        Status = status;
    }

    public bool IsConnected
    {
        get { return Status == DatabaseConnectionStatus.Connected; }
    }
}

public static class DatabaseConnectionHelper
{
    private const string UserProtectedPasswordPrefix = "dpapi:";
    private const string MachineProtectedPasswordPrefix = "dpapi-machine:";
    private static readonly byte[] PasswordEntropy =
        Encoding.UTF8.GetBytes("GESTIONFINANCIERE connectionStrings v1");
    private static readonly object HealthLock = new object();
    private static readonly string[] RequiredTables = new[]
    {
        "UTILISATEURS", "CONTENUS", "PHOTOS", "PARAMETRES_APPLICATION",
        "ADMINISTRATEURS", "JOURNAL_ACTIVITES"
    };

    public static string ConnectionString
    {
        get
        {
            return ReadConnectionString("MaConnexion");
        }
    }

    public static string MasterConnectionString
    {
        get
        {
            string masterConnectionString = ReadConnectionString("MasterConnection");
            if (!String.IsNullOrWhiteSpace(masterConnectionString))
                return masterConnectionString;

            string connectionString = ConnectionString;
            if (String.IsNullOrWhiteSpace(connectionString))
                return String.Empty;
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
            builder.InitialCatalog = "master";
            return builder.ConnectionString;
        }
    }

    public static string ProtectConnectionStringForStorage(string connectionString)
    {
        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.IntegratedSecurity || String.IsNullOrEmpty(builder.Password) ||
            builder.Password.StartsWith(UserProtectedPasswordPrefix, StringComparison.Ordinal) ||
            builder.Password.StartsWith(MachineProtectedPasswordPrefix, StringComparison.Ordinal))
            return builder.ConnectionString;

        byte[] password = Encoding.UTF8.GetBytes(builder.Password);
        byte[] protectedPassword = null;
        string protectedPrefix;
        try
        {
            try
            {
                protectedPassword = TransformPassword(password, true, "LocalMachine");
                protectedPrefix = MachineProtectedPasswordPrefix;
            }
            catch (CryptographicException machineScopeException)
            {
                try
                {
                    protectedPassword = TransformPassword(password, true, "CurrentUser");
                    protectedPrefix = UserProtectedPasswordPrefix;
                }
                catch (CryptographicException userScopeException)
                {
                    throw new CryptographicException(
                        "Windows DPAPI ne peut pas protéger le mot de passe en portée machine ni utilisateur.",
                        new AggregateException(machineScopeException, userScopeException));
                }
            }

            builder.Password = protectedPrefix + Convert.ToBase64String(protectedPassword);
            return builder.ConnectionString;
        }
        finally
        {
            Array.Clear(password, 0, password.Length);
            if (protectedPassword != null)
                Array.Clear(protectedPassword, 0, protectedPassword.Length);
        }
    }

    private static byte[] TransformPassword(byte[] password, bool protect, string scopeName)
    {
        string securityAssemblyPath = Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "System.Security.dll");
        Assembly securityAssembly = Assembly.LoadFrom(securityAssemblyPath);
        Type protectedDataType = securityAssembly.GetType(
            "System.Security.Cryptography.ProtectedData", true);
        Type scopeType = securityAssembly.GetType(
            "System.Security.Cryptography.DataProtectionScope", true);
        MethodInfo transform = protectedDataType.GetMethod(
            protect ? "Protect" : "Unprotect",
            new[] { typeof(byte[]), typeof(byte[]), scopeType });
        if (transform == null)
            throw new InvalidOperationException("Windows DPAPI is unavailable.");

        try
        {
            return (byte[])transform.Invoke(null, new[]
            {
                (object)password,
                PasswordEntropy,
                Enum.Parse(scopeType, scopeName)
            });
        }
        catch (TargetInvocationException exception)
        {
            CryptographicException cryptographicException =
                exception.InnerException as CryptographicException;
            if (cryptographicException != null)
                throw cryptographicException;
            throw new CryptographicException("Windows DPAPI could not process the SQL password.",
                exception.InnerException ?? exception);
        }
    }

    private static string ReadConnectionString(string name)
    {
        string storedConnectionString = ReadStoredConnectionString(name);
        if (String.IsNullOrWhiteSpace(storedConnectionString))
            return String.Empty;

        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(storedConnectionString);
        string prefix;
        string scopeName;
        if (builder.Password.StartsWith(MachineProtectedPasswordPrefix, StringComparison.Ordinal))
        {
            prefix = MachineProtectedPasswordPrefix;
            scopeName = "LocalMachine";
        }
        else if (builder.Password.StartsWith(UserProtectedPasswordPrefix, StringComparison.Ordinal))
        {
            prefix = UserProtectedPasswordPrefix;
            scopeName = "CurrentUser";
        }
        else
            return builder.ConnectionString;

        byte[] protectedPassword = Convert.FromBase64String(
            builder.Password.Substring(prefix.Length));
        byte[] password = null;
        try
        {
            password = TransformPassword(protectedPassword, false, scopeName);
            builder.Password = Encoding.UTF8.GetString(password);
            return builder.ConnectionString;
        }
        finally
        {
            Array.Clear(protectedPassword, 0, protectedPassword.Length);
            if (password != null)
                Array.Clear(password, 0, password.Length);
        }
    }

    internal static string ReadStoredConnectionString(string name)
    {
        HttpContext context = HttpContext.Current;
        string path = context == null
            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "conn.config")
            : context.Server.MapPath("~/conn.config");
        if (!File.Exists(path))
            return String.Empty;

        XmlDocument document = new XmlDocument();
        document.XmlResolver = null;
        try
        {
            document.Load(path);
        }
        catch (XmlException exception)
        {
            throw new ConfigurationErrorsException("conn.config contient un XML invalide.", exception);
        }
        XmlNodeList entries = document.SelectNodes("/connectionStrings/add");
        foreach (XmlNode entry in entries)
        {
            XmlAttribute entryName = entry.Attributes == null ? null : entry.Attributes["name"];
            XmlAttribute value = entry.Attributes == null ? null : entry.Attributes["connectionString"];
            if (entryName != null && value != null &&
                String.Equals(entryName.Value, name, StringComparison.Ordinal))
                return value.Value;
        }
        return String.Empty;
    }

    public static DatabaseHealth CheckCurrentConnection()
    {
        string connectionString;
        try
        {
            connectionString = ConnectionString;
        }
        catch (ConfigurationErrorsException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (UnauthorizedAccessException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (System.Security.SecurityException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (IOException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (CryptographicException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (FormatException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.SecureStorageUnavailable);
        }
        catch (ArgumentException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.InvalidConfiguration);
        }

        if (String.IsNullOrWhiteSpace(connectionString))
            return new DatabaseHealth(DatabaseConnectionStatus.MissingConfiguration);

        try
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
            if (String.IsNullOrWhiteSpace(builder.DataSource) ||
                String.IsNullOrWhiteSpace(builder.InitialCatalog))
            {
                return new DatabaseHealth(DatabaseConnectionStatus.InvalidConfiguration);
            }

            builder.ConnectTimeout = builder.ConnectTimeout == 0
                ? 5
                : Math.Min(builder.ConnectTimeout, 5);
            using (SqlConnection connection = new SqlConnection(builder.ConnectionString))
            {
                connection.Open();
                bool hasRequiredSchema;
                try
                {
                    hasRequiredSchema = HasRequiredSchema(connection);
                }
                catch (SqlException)
                {
                    return new DatabaseHealth(DatabaseConnectionStatus.IncompatibleSchema);
                }
                if (!hasRequiredSchema)
                    return new DatabaseHealth(DatabaseConnectionStatus.IncompatibleSchema);
            }
            return new DatabaseHealth(DatabaseConnectionStatus.Connected);
        }
        catch (ArgumentException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.InvalidConfiguration);
        }
        catch (InvalidOperationException)
        {
            return new DatabaseHealth(DatabaseConnectionStatus.InvalidConfiguration);
        }
        catch (SqlException exception)
        {
            foreach (SqlError error in exception.Errors)
                if (error.Number == 18456 || error.Number == 4060 || error.Number == 916)
                    return new DatabaseHealth(DatabaseConnectionStatus.AccessDenied);

            return IsConnectionFailure(exception)
                ? new DatabaseHealth(DatabaseConnectionStatus.Unavailable)
                : new DatabaseHealth(DatabaseConnectionStatus.InvalidConfiguration);
        }
    }

    public static DatabaseHealth GetCachedHealth()
    {
        HttpContext context = HttpContext.Current;
        if (context == null)
            return CheckCurrentConnection();

        const string cacheKey = "QRCOLLECT_DATABASE_HEALTH";
        DatabaseHealth health = context.Cache[cacheKey] as DatabaseHealth;
        if (health != null)
            return health;

        lock (HealthLock)
        {
            health = context.Cache[cacheKey] as DatabaseHealth;
            if (health == null)
            {
                health = CheckCurrentConnection();
                context.Cache.Insert(cacheKey, health, null, DateTime.UtcNow.AddSeconds(15),
                    Cache.NoSlidingExpiration);
            }
        }
        return health;
    }

    public static void InvalidateHealthCache()
    {
        HttpContext context = HttpContext.Current;
        if (context != null)
            context.Cache.Remove("QRCOLLECT_DATABASE_HEALTH");
    }

    public static bool HasRequiredSchema(SqlConnection connection)
    {
        return GetMissingRequiredTables(connection).Length == 0;
    }

    public static string[] GetMissingRequiredTables(SqlConnection connection)
    {
        const string sql = @"
SELECT t.name
FROM sys.tables AS t
WHERE t.schema_id = SCHEMA_ID('dbo')
  AND t.name IN (@t0, @t1, @t2, @t3, @t4, @t5);";

        HashSet<string> found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (SqlCommand command = new SqlCommand(sql, connection))
        {
            command.CommandTimeout = 5;
            for (int i = 0; i < RequiredTables.Length; i++)
                command.Parameters.Add("@t" + i, SqlDbType.NVarChar, 128).Value = RequiredTables[i];

            using (SqlDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                    found.Add(reader.GetString(0));
            }
        }

        List<string> missing = new List<string>();
        foreach (string tableName in RequiredTables)
        {
            if (!found.Contains(tableName))
                missing.Add(tableName);
        }
        return missing.ToArray();
    }

    public static bool IsConnectionFailure(Exception exception)
    {
        while (exception != null)
        {
            SqlException sqlException = exception as SqlException;
            if (sqlException != null)
            {
                foreach (SqlError error in sqlException.Errors)
                {
                    switch (error.Number)
                    {
                        case -2:
                        case -1:
                        case 2:
                        case 40:
                        case 53:
                        case 64:
                        case 121:
                        case 233:
                        case 258:
                        case 4060:
                        case 18456:
                        case 10053:
                        case 10054:
                        case 10060:
                        case 10061:
                        case 11001:
                        case 10928:
                        case 10929:
                        case 40197:
                        case 40501:
                            return true;
                    }
                }
            }
            exception = exception.InnerException;
        }
        return false;
    }
}
