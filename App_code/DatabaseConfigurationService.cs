using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Configuration;
using System.Xml;

public sealed class DatabaseSetupResult
{
    public bool Success { get; private set; }
    public string Message { get; private set; }

    public DatabaseSetupResult(bool success, string message)
    {
        Success = success;
        Message = message;
    }
}

public static class DatabaseConfigurationService
{
    private const int ConnectionTimeoutSeconds = 15;

    public static string BuildConnectionString(string server, string instance, string database,
        bool integratedSecurity, string username, string password, bool encrypt,
        bool trustServerCertificate)
    {
        server = (server ?? String.Empty).Trim();
        instance = (instance ?? String.Empty).Trim();
        database = (database ?? String.Empty).Trim();

        if (server.Length == 0 || server.Length > 128 || server.IndexOf(';') >= 0 ||
            server.IndexOf('=') >= 0 || server.IndexOf('\r') >= 0 || server.IndexOf('\n') >= 0)
            throw new ArgumentException("Le nom du serveur SQL est invalide.");
        if (instance.Length > 128 || instance.IndexOfAny(new[] { '\\', '/', ';', '=' }) >= 0)
            throw new ArgumentException("Le nom de l'instance SQL est invalide.");
        if (!IsValidDatabaseName(database))
            throw new ArgumentException("Le nom de la base de données est invalide.");
        if (!integratedSecurity && (String.IsNullOrWhiteSpace(username) || String.IsNullOrEmpty(password)))
            throw new ArgumentException("Le nom d'utilisateur et le mot de passe SQL sont requis.");
        if (username != null && username.Length > 128)
            throw new ArgumentException("Le nom d'utilisateur SQL est trop long.");
        if (password != null && password.Length > 128)
            throw new ArgumentException("Le mot de passe SQL est trop long.");

        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder();
        builder.DataSource = instance.Length == 0 ? server : server + "\\" + instance;
        builder.InitialCatalog = database;
        builder.IntegratedSecurity = integratedSecurity;
        builder.PersistSecurityInfo = false;
        builder.ConnectTimeout = ConnectionTimeoutSeconds;
        builder.Encrypt = encrypt;
        builder.TrustServerCertificate = trustServerCertificate;
        builder.ApplicationName = "GESTION FINANCIERE";
        if (!integratedSecurity)
        {
            builder.UserID = username.Trim();
            builder.Password = password;
        }
        return builder.ConnectionString;
    }

    public static DatabaseSetupResult TestConnection(string connectionString, bool requireCompatibleSchema)
    {
        try
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
            builder.ConnectTimeout = ConnectionTimeoutSeconds;
            string databaseName = builder.InitialCatalog;
            if (String.IsNullOrWhiteSpace(databaseName))
                return new DatabaseSetupResult(false, "Le nom de la base de données est requis.");

            builder.InitialCatalog = "master";
            using (SqlConnection serverConnection = new SqlConnection(builder.ConnectionString))
            {
                serverConnection.Open();
            }

            builder.InitialCatalog = databaseName;
            using (SqlConnection databaseConnection = new SqlConnection(builder.ConnectionString))
            {
                databaseConnection.Open();
                if (requireCompatibleSchema && !DatabaseConnectionHelper.HasRequiredSchema(databaseConnection))
                    return new DatabaseSetupResult(false,
                        "L’accès à la base fonctionne, mais son schéma n’est pas compatible avec GESTION FINANCIERE. Aucune donnée n'a été modifiée.");
            }
            return new DatabaseSetupResult(true,
                "Le serveur, l’authentification et l’accès à la base ont été vérifiés avec succès.");
        }
        catch (ArgumentException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (InvalidOperationException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (SqlException exception)
        {
            return new DatabaseSetupResult(false, GetSafeConnectionMessage(exception));
        }
    }

    public static DatabaseSetupResult ListAccessibleDatabases(string connectionString, out List<string> databases)
    {
        databases = new List<string>();
        try
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
            builder.InitialCatalog = "master";
            builder.ConnectTimeout = ConnectionTimeoutSeconds;
            using (SqlConnection connection = new SqlConnection(builder.ConnectionString))
            {
                connection.Open();
                using (SqlCommand command = new SqlCommand(@"
SELECT name
FROM sys.databases
WHERE database_id > 4
  AND state = 0
  AND HAS_DBACCESS(name) = 1
ORDER BY name;", connection))
                {
                    command.CommandTimeout = ConnectionTimeoutSeconds;
                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                            databases.Add(reader.GetString(0));
                    }
                }
            }
            return new DatabaseSetupResult(true, databases.Count == 0
                ? "Aucune base utilisateur en ligne n’est accessible avec ces identifiants."
                : String.Format("{0} base(s) accessible(s) chargée(s).", databases.Count));
        }
        catch (ArgumentException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (InvalidOperationException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (SqlException exception)
        {
            return new DatabaseSetupResult(false, GetSafeConnectionMessage(exception));
        }
    }

    public static DatabaseSetupResult TestServerConnection(string connectionString)
    {
        try
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(connectionString);
            builder.InitialCatalog = "master";
            builder.ConnectTimeout = ConnectionTimeoutSeconds;
            using (SqlConnection connection = new SqlConnection(builder.ConnectionString))
            {
                connection.Open();
                using (SqlCommand command = new SqlCommand(
                    "SELECT CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') = 1 THEN 1 ELSE 0 END;",
                    connection))
                {
                    command.CommandTimeout = ConnectionTimeoutSeconds;
                    if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                        return new DatabaseSetupResult(false,
                            "Le serveur répond, mais le compte ne dispose pas de la permission de création. Demandez à un administrateur SQL Server de créer la base ou d'accorder temporairement cette permission.");
                }
            }
            return new DatabaseSetupResult(true, "Le serveur est accessible et le compte peut créer une base de données.");
        }
        catch (ArgumentException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (InvalidOperationException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }
        catch (SqlException exception)
        {
            return new DatabaseSetupResult(false, GetSafeConnectionMessage(exception));
        }
    }

    public static DatabaseSetupResult CreateAndInitialize(string connectionString, string databaseName)
    {
        databaseName = (databaseName ?? String.Empty).Trim();
        if (!IsValidDatabaseName(databaseName))
            return new DatabaseSetupResult(false, "Le nom de la base de données est invalide.");

        SqlConnectionStringBuilder databaseBuilder;
        try
        {
            databaseBuilder = new SqlConnectionStringBuilder(connectionString);
            databaseBuilder.ConnectTimeout = ConnectionTimeoutSeconds;
        }
        catch (ArgumentException)
        {
            return new DatabaseSetupResult(false, "Les paramètres de connexion sont incomplets ou invalides.");
        }

        bool databaseCreated = false;
        try
        {
            SqlConnectionStringBuilder masterBuilder =
                new SqlConnectionStringBuilder(databaseBuilder.ConnectionString);
            masterBuilder.InitialCatalog = "master";
            using (SqlConnection master = new SqlConnection(masterBuilder.ConnectionString))
            {
                master.Open();
                using (SqlCommand check = new SqlCommand(
                    "SELECT DB_ID(@databaseName), CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') = 1 THEN 1 ELSE 0 END;",
                    master))
                {
                    check.Parameters.Add("@databaseName", SqlDbType.NVarChar, 128).Value = databaseName;
                    using (SqlDataReader reader = check.ExecuteReader())
                    {
                        reader.Read();
                        if (reader.GetValue(0) != DBNull.Value)
                            return new DatabaseSetupResult(false,
                                "Cette base existe déjà. Elle n'a pas été modifiée. Utilisez l'option de connexion à une base existante.");
                        if (Convert.ToInt32(reader.GetValue(1)) != 1)
                            return new DatabaseSetupResult(false,
                                "Le compte ne dispose plus de la permission de création. La base n'a pas été créée.");
                    }
                }

                using (SqlCommand create = new SqlCommand(@"
DECLARE @quotedDatabaseName nvarchar(258) = QUOTENAME(@databaseName);
IF @quotedDatabaseName IS NULL
BEGIN
    RAISERROR('Le nom de base de données est invalide.', 16, 1);
    RETURN;
END;
EXEC(N'CREATE DATABASE ' + @quotedDatabaseName);", master))
                {
                    create.Parameters.Add("@databaseName", SqlDbType.NVarChar, 128).Value = databaseName;
                    create.CommandTimeout = 60;
                    create.ExecuteNonQuery();
                }
                databaseCreated = true;
            }

            databaseBuilder.InitialCatalog = databaseName;
            string newDatabaseConnectionString = databaseBuilder.ConnectionString;
            InitializeFromOfficialSchema(newDatabaseConnectionString);

            DatabaseSetupResult schemaResult = TestConnection(newDatabaseConnectionString, true);
            if (!schemaResult.Success)
                return new DatabaseSetupResult(false,
                    "La base a été créée, mais la vérification du schéma a échoué. " +
                    schemaResult.Message + " La configuration n'a pas été enregistrée.");

            return new DatabaseSetupResult(true,
                "La base a été créée et initialisée avec le script officiel. Confirmez pour enregistrer sa configuration.");
        }
        catch (SqlException exception)
        {
            if (databaseCreated)
            {
                string scriptError = HasInvalidInsertShape(exception)
                    ? "Le script officiel contient une instruction INSERT dont les valeurs ne correspondent pas aux colonnes."
                    : GetSafeConnectionMessage(exception);
                return new DatabaseSetupResult(false,
                    "La base a été créée, mais le script officiel d'initialisation a échoué. Elle peut rester incomplète. " +
                    scriptError + " Aucune configuration n'a été enregistrée.");
            }
            return new DatabaseSetupResult(false, GetSafeConnectionMessage(exception));
        }
        catch (IOException)
        {
            return new DatabaseSetupResult(false, databaseCreated
                ? "La base a été créée, mais le script officiel d'initialisation est introuvable ou illisible. Elle peut rester incomplète. Aucune configuration n'a été enregistrée."
                : "Le script officiel d'initialisation est introuvable ou illisible. La base n'a pas été créée.");
        }
        catch (UnauthorizedAccessException)
        {
            return new DatabaseSetupResult(false, databaseCreated
                ? "La base a été créée, mais IIS ne peut pas lire le script officiel d'initialisation. Elle peut rester incomplète. Aucune configuration n'a été enregistrée."
                : "IIS ne peut pas lire le script officiel d'initialisation. La base n'a pas été créée.");
        }
        catch (InvalidDataException)
        {
            return new DatabaseSetupResult(false, databaseCreated
                ? "La base a été créée, mais le script officiel contient une opération qui ne peut pas être exécutée sans risque. Elle peut rester incomplète. Aucune configuration n'a été enregistrée."
                : "Le script officiel contient une opération qui ne peut pas être exécutée sans risque. La base n'a pas été créée.");
        }
    }

    public static DatabaseSetupResult SaveExistingConnection(string connectionString)
    {
        DatabaseSetupResult test = TestConnection(connectionString, true);
        if (!test.Success)
            return test;

        try
        {
            SaveConnectionStrings(connectionString);
            return new DatabaseSetupResult(true, "La connexion existante a été enregistrée.");
        }
        catch (ConfigurationErrorsException exception)
        {
            LogConnectionSaveFailure(exception);
            Exception cause = GetConnectionSaveFailureCause(exception);
            return new DatabaseSetupResult(false,
                WasConfigurationRollbackFailure(exception)
                    ? "La connexion est valide, mais l'enregistrement de conn.config a échoué et sa restauration automatique n'a pas pu être confirmée. Vérifiez le fichier avant de redémarrer l'application."
                    : cause is UnauthorizedAccessException
                        ? "La connexion est valide, mais IIS n'a pas les droits nécessaires pour remplacer conn.config ou créer sa sauvegarde."
                        : cause is IOException
                            ? "La connexion est valide, mais une erreur d'écriture ou de remplacement empêche la mise à jour de conn.config."
                            : cause is CryptographicException
                                ? "La connexion est valide, mais le mot de passe n’a pas pu être chiffré par Windows DPAPI."
                                : "La connexion est valide, mais la vérification de conn.config a échoué. Consultez le journal database_configuration.log côté serveur.");
        }
        catch (UnauthorizedAccessException exception)
        {
            LogConnectionSaveFailure(exception);
            return new DatabaseSetupResult(false,
                "La connexion est valide, mais IIS ne peut pas écrire conn.config. Accordez au pool IIS les droits nécessaires sur ce fichier et son dossier. La configuration active n'a pas été remplacée.");
        }
        catch (IOException exception)
        {
            LogConnectionSaveFailure(exception);
            return new DatabaseSetupResult(false,
                "La connexion est valide, mais conn.config n'a pas pu être écrit. La configuration active n'a pas été remplacée.");
        }
        catch (CryptographicException exception)
        {
            LogConnectionSaveFailure(exception);
            return new DatabaseSetupResult(false,
                "La connexion est valide, mais le mot de passe n’a pas pu être chiffré par Windows DPAPI. La configuration active n’a pas été remplacée.");
        }
        catch (Exception exception)
        {
            LogConnectionSaveFailure(exception);
            return new DatabaseSetupResult(false,
                "La connexion est valide, mais une erreur inattendue a empêché l'enregistrement de conn.config. Consultez les journaux côté serveur.");
        }
    }

    private static void InitializeFromOfficialSchema(string connectionString)
    {
        string scriptPath = HttpContext.Current.Server.MapPath("~/update/BDDSQLCONSO.sql");
        string script = File.ReadAllText(scriptPath);
        string[] batches = Regex.Split(script, @"(?im)^\s*GO\s*(?:--.*)?$");

        using (SqlConnection connection = new SqlConnection(connectionString))
        {
            connection.Open();
            foreach (string rawBatch in batches)
            {
                string batch = rawBatch.Trim();
                if (batch.Length == 0 ||
                    Regex.IsMatch(batch, @"(?im)^\s*USE\s+", RegexOptions.CultureInvariant) ||
                    Regex.IsMatch(batch, @"\b(DROP|ALTER|CREATE)\s+DATABASE\b", RegexOptions.IgnoreCase))
                    continue;
                if (Regex.IsMatch(batch, @"\b(DROP|TRUNCATE)\s+TABLE\b|\bDELETE\s+FROM\b",
                    RegexOptions.IgnoreCase))
                    throw new InvalidDataException("Le script contient une opération destructive sur des données.");

                using (SqlCommand command = new SqlCommand(batch, connection))
                {
                    command.CommandTimeout = 120;
                    command.ExecuteNonQuery();
                }
            }
        }
    }

    private static void SaveConnectionStrings(string connectionString)
    {
        string previousMain = DatabaseConnectionHelper.ConnectionString;
        string previousMaster = DatabaseConnectionHelper.MasterConnectionString;
        string previousStoredMain = GetStoredConnectionString("MaConnexion");
        string previousStoredMaster = GetStoredConnectionString("MasterConnection");
        string masterConnectionString = previousMaster;
        if (String.IsNullOrWhiteSpace(masterConnectionString) ||
            UsesSameServerAndCredentials(previousMain, masterConnectionString))
        {
            SqlConnectionStringBuilder masterBuilder = new SqlConnectionStringBuilder(connectionString);
            masterBuilder.InitialCatalog = "master";
            masterConnectionString = masterBuilder.ConnectionString;
        }

        string path = HttpContext.Current.Server.MapPath("~/conn.config");
        string backupPath = null;
        bool createdNewFile = false;
        string saveStage = "protection des mots de passe";
        try
        {
            string protectedMain = DatabaseConnectionHelper.ProtectConnectionStringForStorage(connectionString);
            string protectedMaster =
                DatabaseConnectionHelper.ProtectConnectionStringForStorage(masterConnectionString);
            string externalSection = CreateReadableConnectionStrings(
                protectedMain, protectedMaster);
            saveStage = "remplacement atomique de conn.config";
            backupPath = WriteExternalSectionAtomically(path, externalSection, out createdNewFile);
            saveStage = "vérification du fichier enregistré";
            if (!StoredConnectionStringsMatch(path, protectedMain, protectedMaster))
                throw new ConfigurationErrorsException(
                    "Les valeurs écrites dans conn.config ne correspondent pas aux valeurs demandées.");

            saveStage = "actualisation de la configuration";
            if (!String.Equals(DatabaseConnectionHelper.ConnectionString,
                    connectionString, StringComparison.Ordinal) ||
                !String.Equals(DatabaseConnectionHelper.MasterConnectionString,
                    masterConnectionString, StringComparison.Ordinal))
                throw new ConfigurationErrorsException(
                    "Les chaînes enregistrées dans conn.config n'ont pas pu être relues correctement.");

            if (!String.IsNullOrEmpty(backupPath))
            {
                try
                {
                    File.Delete(backupPath);
                }
                catch (IOException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Verified connection config backup cleanup failed: {0}", exception.GetType().FullName);
                }
                catch (UnauthorizedAccessException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Verified connection config backup cleanup failed: {0}", exception.GetType().FullName);
                }
                catch (System.Security.SecurityException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Verified connection config backup cleanup failed: {0}", exception.GetType().FullName);
                }
            }
            backupPath = null;
            DatabaseConnectionHelper.InvalidateHealthCache();
        }
        catch (Exception saveException)
        {
            saveException.Data["DatabaseConfigurationSaveStage"] = saveStage;
            if (createdNewFile && File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                    if (File.Exists(path))
                        throw new ConfigurationErrorsException(
                            "Le fichier conn.config créé n'a pas pu être supprimé pendant la restauration.");
                }
                catch (Exception rollbackException)
                {
                    throw new ConfigurationErrorsException(
                        "L'enregistrement a échoué et la suppression du nouveau fichier conn.config a également échoué.",
                        new AggregateException(saveException, rollbackException));
                }
            }
            else if (!String.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
            {
                try
                {
                    RestoreExternalSection(path, backupPath);
                    if (!String.Equals(DatabaseConnectionHelper.ReadStoredConnectionString("MaConnexion"),
                            previousStoredMain, StringComparison.Ordinal) ||
                        !String.Equals(DatabaseConnectionHelper.ReadStoredConnectionString("MasterConnection"),
                            previousStoredMaster, StringComparison.Ordinal) ||
                        !String.Equals(DatabaseConnectionHelper.ConnectionString,
                            previousMain, StringComparison.Ordinal) ||
                        !String.Equals(DatabaseConnectionHelper.MasterConnectionString,
                            previousMaster, StringComparison.Ordinal))
                    {
                        throw new ConfigurationErrorsException(
                            "La configuration précédente n'a pas pu être vérifiée après restauration.");
                    }
                }
                catch (Exception rollbackException)
                {
                    throw new ConfigurationErrorsException(
                        "L'enregistrement a échoué et la restauration de la configuration précédente a également échoué.",
                        new AggregateException(saveException, rollbackException));
                }
            }
            if (saveException is UnauthorizedAccessException)
                throw new ConfigurationErrorsException("IIS ne peut pas écrire conn.config.", saveException);
            if (saveException is IOException)
                throw new ConfigurationErrorsException("conn.config ne peut pas être écrit.", saveException);
            throw;
        }
    }

    private static bool WasConfigurationRollbackFailure(ConfigurationErrorsException exception)
    {
        return exception.InnerException is AggregateException;
    }

    private static Exception GetConnectionSaveFailureCause(Exception exception)
    {
        Exception cause = exception;
        while (cause.InnerException != null)
            cause = cause.InnerException;
        return cause;
    }

    private static bool StoredConnectionStringsMatch(string path, string expectedMain, string expectedMaster)
    {
        XmlDocument document = new XmlDocument();
        document.XmlResolver = null;
        document.Load(path);

        string main = null;
        string master = null;
        XmlNodeList entries = document.SelectNodes("/connectionStrings/add");
        foreach (XmlNode entry in entries)
        {
            XmlAttribute name = entry.Attributes == null ? null : entry.Attributes["name"];
            XmlAttribute value = entry.Attributes == null ? null : entry.Attributes["connectionString"];
            if (name == null || value == null)
                continue;
            if (String.Equals(name.Value, "MaConnexion", StringComparison.Ordinal))
                main = value.Value;
            else if (String.Equals(name.Value, "MasterConnection", StringComparison.Ordinal))
                master = value.Value;
        }

        return String.Equals(main, expectedMain, StringComparison.Ordinal) &&
            String.Equals(master, expectedMaster, StringComparison.Ordinal);
    }

    private static string GetStoredConnectionString(string name)
    {
        return DatabaseConnectionHelper.ReadStoredConnectionString(name);
    }

    private static void LogConnectionSaveFailure(Exception exception)
    {
        Exception cause = GetConnectionSaveFailureCause(exception);
        string stage = "unknown";
        for (Exception current = exception; current != null; current = current.InnerException)
        {
            object savedStage = current.Data["DatabaseConfigurationSaveStage"];
            if (savedStage != null)
            {
                stage = Convert.ToString(savedStage);
                break;
            }
        }

        string entry = String.Format(
            "[{0:yyyy-MM-dd HH:mm:ss} UTC] existing_connection_save_error; stage={1}; cause={2}{3}",
            DateTime.UtcNow, stage, cause.GetType().FullName, Environment.NewLine);
        try
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "App_Data", "database_configuration.log");
            File.AppendAllText(path, entry, Encoding.UTF8);
        }
        catch (IOException)
        {
            System.Diagnostics.Trace.TraceError(
                "SQL connection config save failed at stage {0}; cause type {1}.",
                stage, cause.GetType().FullName);
        }
        catch (UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError(
                "SQL connection config save failed at stage {0}; cause type {1}.",
                stage, cause.GetType().FullName);
        }
    }

    private static string CreateReadableConnectionStrings(string main, string master)
    {
        XmlDocument sectionDocument = new XmlDocument();
        sectionDocument.XmlResolver = null;
        sectionDocument.AppendChild(sectionDocument.CreateXmlDeclaration("1.0", "utf-8", null));
        XmlElement sectionRoot = sectionDocument.CreateElement("connectionStrings");
        sectionDocument.AppendChild(sectionRoot);
        AppendConnectionString(sectionDocument, sectionRoot, "MaConnexion", main);
        AppendConnectionString(sectionDocument, sectionRoot, "MasterConnection", master);

        XmlWriterSettings settings = new XmlWriterSettings();
        settings.Encoding = new UTF8Encoding(false);
        settings.Indent = true;
        settings.IndentChars = "  ";
        settings.CloseOutput = false;
        using (MemoryStream stream = new MemoryStream())
        {
            using (XmlWriter writer = XmlWriter.Create(stream, settings))
                sectionDocument.Save(writer);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }

    private static void AppendConnectionString(XmlDocument document, XmlElement section,
        string name, string connectionString)
    {
        XmlElement entry = document.CreateElement("add");
        entry.SetAttribute("name", name);
        entry.SetAttribute("connectionString", connectionString);
        entry.SetAttribute("providerName", "System.Data.SqlClient");
        section.AppendChild(entry);
    }

    private static bool HasInvalidInsertShape(SqlException exception)
    {
        foreach (SqlError error in exception.Errors)
            if (error.Number == 109 || error.Number == 110 || error.Number == 213 || error.Number == 8169)
                return true;
        return false;
    }

    private static string WriteExternalSectionAtomically(string path, string xml, out bool createdNewFile)
    {
        createdNewFile = false;
        string directory = Path.GetDirectoryName(path);
        if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            throw new ConfigurationErrorsException(
                "Le dossier de conn.config est absent ou son chemin ne peut pas être déterminé.");

        string temporaryPath = Path.Combine(directory,
            "conn-" + Guid.NewGuid().ToString("N") + ".config");
        string backupPath = Path.Combine(directory,
            "conn-backup-" + Guid.NewGuid().ToString("N") + ".config");
        byte[] content = new UTF8Encoding(false).GetBytes(xml);
        bool replaced = false;

        try
        {
            using (FileStream stream = new FileStream(temporaryPath, FileMode.CreateNew,
                FileSystemRights.Modify, FileShare.None, 4096, FileOptions.None,
                CreateConnectionFileSecurity()))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(true);
            }

            if (File.Exists(path))
            {
                File.Replace(temporaryPath, path, backupPath);
                replaced = true;
                return backupPath;
            }

            File.Move(temporaryPath, path);
            createdNewFile = true;
            return null;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Temporary connection config cleanup failed: {0}", exception.Message);
                }
                catch (UnauthorizedAccessException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Temporary connection config cleanup failed: {0}", exception.Message);
                }
            }

            if (!replaced && File.Exists(backupPath))
            {
                try
                {
                    File.Delete(backupPath);
                }
                catch (IOException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Connection config backup cleanup failed: {0}", exception.Message);
                }
                catch (UnauthorizedAccessException exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        "Connection config backup cleanup failed: {0}", exception.Message);
                }
            }
        }
    }

    private static void RestoreExternalSection(string path, string backupPath)
    {
        string failedPath = Path.Combine(Path.GetDirectoryName(path),
            "conn-failed-" + Guid.NewGuid().ToString("N") + ".config");
        File.Replace(backupPath, path, failedPath);
        try
        {
            File.Delete(failedPath);
        }
        catch (IOException exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Failed connection config cleanup failed: {0}", exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Failed connection config cleanup failed: {0}", exception.Message);
        }
    }

    private static FileSecurity CreateConnectionFileSecurity()
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.User == null)
            throw new ConfigurationErrorsException(
                "Impossible de déterminer l'identité du pool IIS pour sécuriser conn.config.");

        FileSecurity security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User, FileSystemRights.Modify, AccessControlType.Allow));
        return security;
    }

    private static bool IsValidDatabaseName(string databaseName)
    {
        if (String.IsNullOrWhiteSpace(databaseName) || databaseName.Length > 128)
            return false;

        const string invalidCharacters = "\\/:*?\"<>|";
        foreach (char character in databaseName)
            if (Char.IsControl(character) || invalidCharacters.IndexOf(character) >= 0)
                return false;
        return true;
    }

    private static bool UsesSameServerAndCredentials(string first, string second)
    {
        try
        {
            SqlConnectionStringBuilder firstBuilder = new SqlConnectionStringBuilder(first);
            SqlConnectionStringBuilder secondBuilder = new SqlConnectionStringBuilder(second);
            if (!String.Equals(firstBuilder.DataSource, secondBuilder.DataSource,
                    StringComparison.OrdinalIgnoreCase) ||
                firstBuilder.IntegratedSecurity != secondBuilder.IntegratedSecurity)
                return false;

            return firstBuilder.IntegratedSecurity ||
                   (String.Equals(firstBuilder.UserID, secondBuilder.UserID, StringComparison.Ordinal) &&
                    String.Equals(firstBuilder.Password, secondBuilder.Password, StringComparison.Ordinal));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string GetSafeConnectionMessage(SqlException exception)
    {
        foreach (SqlError error in exception.Errors)
        {
            switch (error.Number)
            {
                case 2:
                case 53:
                case 10060:
                case 10061:
                case 11001:
                    return "Le serveur SQL Server est introuvable ou ne répond pas. Vérifiez le serveur, l'instance et le réseau.";
                case -2:
                    return "Le délai d'attente de 15 secondes est dépassé. Vérifiez le serveur et l'instance SQL Server, ainsi que l'activation de TCP/IP et de SQL Server Browser pour une instance nommée.";
                case 18456:
                    return "L'authentification SQL Server a échoué. Vérifiez le mode d'authentification et les identifiants.";
                case 4060:
                case 916:
                    return "La base de données demandée est introuvable ou inaccessible pour ce compte.";
                case 1801:
                    return "Cette base existe déjà ou a été créée par une opération simultanée. Elle n'a pas été écrasée.";
                case 262:
                case 229:
                    return "Le compte SQL Server ne dispose pas des permissions requises.";
            }
        }
        return "Une erreur SQL Server empêche l'opération. Vérifiez les paramètres et les permissions du compte.";
    }
}
