using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.UI;
using System.Web.UI.WebControls;

public partial class ConfigurationBDD : Page
{
    private const string ExistingConnectionKey = "DATABASE_SETUP_EXISTING_CONNECTION";
    private const string ExistingDatabasesKey = "DATABASE_SETUP_EXISTING_DATABASES";
    private const string ExistingDatabasesFingerprintKey = "DATABASE_SETUP_EXISTING_DATABASES_FINGERPRINT";
    private const string TestedExistingConnectionKey = "DATABASE_SETUP_TESTED_EXISTING_CONNECTION";
    private const string NewConnectionKey = "DATABASE_SETUP_NEW_CONNECTION";
    private const string TestedNewConnectionKey = "DATABASE_SETUP_TESTED_CONNECTION";
    private const string CreatedNewDatabaseKey = "DATABASE_SETUP_CREATED_NEW_DATABASE";
    private static readonly object RateLock = new object();
    private static readonly Dictionary<string, RateState> RateLimits =
        new Dictionary<string, RateState>(StringComparer.Ordinal);
    private bool postbackAllowed = true;
    private string submittedExistingUsername = String.Empty;
    private string submittedExistingPassword = String.Empty;
    private string submittedNewUsername = String.Empty;
    private string submittedNewPassword = String.Empty;
    private bool submittedExistingConnectionChanged;
    private bool submittedExistingDatabaseChanged;
    private bool submittedNewConnectionChanged;
    private bool submittedNewDatabaseChanged;

    private sealed class RateState
    {
        public DateTime WindowStarted;
        public int Count;
    }

    protected void Page_Init(object sender, EventArgs e)
    {
        ViewStateUserKey = Session.SessionID;
    }

    protected void Page_Load(object sender, EventArgs e)
    {
        Response.Cache.SetCacheability(HttpCacheability.NoCache);
        Response.Cache.SetNoStore();
        Response.AppendHeader("X-Content-Type-Options", "nosniff");
        Response.AppendHeader("X-Frame-Options", "DENY");
        Response.AppendHeader("Referrer-Policy", "same-origin");
        if (!IsPostBack)
            hfCsrf.Value = CreateCsrfToken();
        else
        {
            postbackAllowed = ValidatePostback();
            submittedExistingUsername = txtUsername.Text;
            submittedExistingPassword = txtPassword.Text;
            submittedNewUsername = txtNewUsername.Text;
            submittedNewPassword = txtNewPassword.Text;
            submittedExistingConnectionChanged = hfExistingConnectionChanged.Value == "1";
            submittedExistingDatabaseChanged = hfExistingDatabaseChanged.Value == "1";
            submittedNewConnectionChanged = hfNewConnectionChanged.Value == "1";
            submittedNewDatabaseChanged = hfNewDatabaseChanged.Value == "1";
            txtPassword.Text = String.Empty;
            txtNewPassword.Text = String.Empty;
        }

        if (!AuthHelper.GetLicenceInfo().IsValid)
        {
            ShowLicenseError();
            return;
        }

        DatabaseHealth health = DatabaseConnectionHelper.GetCachedHealth();
        if (health.IsConnected)
        {
            if (!AuthHelper.IsAuthenticated(Context) ||
                (!AuthHelper.IsSuperAdmin() && !AuthHelper.IsAdmin()))
            {
                Response.Redirect(VirtualPathUtility.ToAbsolute("~/auth/Login.aspx"), false);
                Context.ApplicationInstance.CompleteRequest();
                return;
            }
            ShowSetup();
            return;
        }

        if (!IsLocalSetupRequest())
        {
            Response.StatusCode = 403;
            Response.TrySkipIisCustomErrors = true;
            pnlSetup.Visible = false;
            return;
        }

        ShowSetup();
    }

    protected void btnShowExisting_Click(object sender, EventArgs e)
    {
        if (!CanConfigure()) return;
        ClearExistingProgress(true);
        ClearNewProgress(true);
        txtServer.Text = String.Empty;
        txtUsername.Text = String.Empty;
        txtPassword.Text = String.Empty;
        pnlExisting.Visible = true;
        pnlNew.Visible = false;
        lblMessage.Text = String.Empty;
        UpdateSqlCredentialVisibility();
    }

    protected void btnShowNew_Click(object sender, EventArgs e)
    {
        if (!CanConfigure()) return;
        ClearExistingProgress(true);
        ClearNewProgress(true);
        txtNewServer.Text = String.Empty;
        txtNewDatabase.Text = String.Empty;
        pnlNew.Visible = true;
        pnlExisting.Visible = false;
        lblMessage.Text = String.Empty;
    }

    protected void ddlAuthentication_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (!CanConfigure()) return;
        ClearExistingProgress(true);
        UpdateSqlCredentialVisibility();
    }

    protected void btnLoadConfiguredDatabases_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlExisting.Visible ||
            !AllowOperation("load_configured_databases")) return;
        try
        {
            string connectionString = BuildExistingConnectionString("master", !submittedExistingConnectionChanged);
            Session[ExistingConnectionKey] = connectionString;
            List<string> databases;
            DatabaseSetupResult result =
                DatabaseConfigurationService.ListAccessibleDatabases(connectionString, out databases);
            ClearExistingProgress(false);
            if (result.Success)
            {
                Session[ExistingDatabasesKey] = databases;
                Session[ExistingDatabasesFingerprintKey] = HashConnectionString(connectionString, String.Empty);
                BindExistingDatabaseOptions(databases);
                pnlExistingDatabases.Visible = true;
                btnTestExisting.Visible = databases.Count > 0;
            }
            else
            {
                BindExistingDatabaseOptions(new List<string>());
                pnlExistingDatabases.Visible = false;
                btnTestExisting.Visible = false;
            }
            pnlExisting.Visible = true;
            pnlNew.Visible = false;
            hfExistingConnectionChanged.Value = "0";
            hfExistingDatabaseChanged.Value = "0";
            txtPassword.Text = String.Empty;
            SetMessage(result.Message, result.Success
                ? (databases.Count == 0 ? "warning" : "success")
                : "error");
            LogOperation(result.Success ? "existing_database_list_loaded" : "existing_database_list_failed");
        }
        catch (ArgumentException exception)
        {
            ClearExistingProgress(true);
            BindExistingDatabaseOptions(new List<string>());
            SetMessage(exception.Message, "error");
        }
    }

    protected void btnTestExisting_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlExisting.Visible || !pnlExistingDatabases.Visible ||
            !AllowOperation("test_existing")) return;
        if (submittedExistingConnectionChanged)
        {
            ClearExistingProgress(true);
            SetMessage("Les paramètres de connexion ont changé. Affichez à nouveau les bases accessibles avant de poursuivre.", "warning");
            return;
        }
        try
        {
            string masterConnectionString = BuildExistingConnectionString("master", true);
            if (!IsExistingDatabaseListCurrent(masterConnectionString))
            {
                ClearExistingProgress(true);
                SetMessage("La liste des bases n’est plus valide pour ces paramètres. Affichez à nouveau les bases accessibles.", "warning");
                return;
            }

            string databaseName = ddlExistingDatabases.SelectedValue;
            if (!IsListedExistingDatabase(databaseName))
            {
                btnSaveExisting.Visible = false;
                Session.Remove(TestedExistingConnectionKey);
                SetMessage("Sélectionnez une base dans la liste des bases accessibles.", "warning");
                return;
            }

            string connectionString = BuildExistingConnectionString(databaseName, true);
            DatabaseSetupResult result = DatabaseConfigurationService.TestConnection(connectionString, true);
            Session[TestedExistingConnectionKey] = result.Success
                ? HashConnectionString(connectionString, databaseName)
                : null;
            btnSaveExisting.Visible = result.Success;
            hfExistingDatabaseChanged.Value = "0";
            SetMessage(result.Message, result.Success ? "success" : "error");
            LogOperation(result.Success ? "existing_connection_test_succeeded" : "existing_connection_test_failed");
        }
        catch (ArgumentException exception)
        {
            btnSaveExisting.Visible = false;
            Session.Remove(TestedExistingConnectionKey);
            SetMessage(exception.Message, "error");
        }
    }

    protected void btnSaveExisting_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlExisting.Visible || !pnlExistingDatabases.Visible ||
            !AllowOperation("save_existing")) return;
        if (submittedExistingConnectionChanged || submittedExistingDatabaseChanged)
        {
            ClearExistingProgress(submittedExistingConnectionChanged);
            SetMessage("Les paramètres de connexion ou la base sélectionnée ont changé. Refaites le test avant l’enregistrement.", "warning");
            return;
        }
        try
        {
            string databaseName = ddlExistingDatabases.SelectedValue;
            string connectionString = BuildExistingConnectionString(databaseName, true);
            if (!IsExistingDatabaseListCurrent(BuildExistingConnectionString("master", true)) ||
                !IsListedExistingDatabase(databaseName) ||
                !String.Equals(Session[TestedExistingConnectionKey] as string,
                    HashConnectionString(connectionString, databaseName), StringComparison.Ordinal))
            {
                btnSaveExisting.Visible = false;
                Session.Remove(TestedExistingConnectionKey);
                SetMessage("La configuration n’a pas été testée avec succès pour cette base et ces paramètres. Refaites le test.", "warning");
                return;
            }

            DatabaseSetupResult finalTest = DatabaseConfigurationService.TestConnection(connectionString, true);
            if (!finalTest.Success)
            {
                btnSaveExisting.Visible = false;
                Session.Remove(TestedExistingConnectionKey);
                SetMessage(finalTest.Message, "error");
                LogOperation("existing_connection_final_test_failed");
                return;
            }

            DatabaseSetupResult result =
                DatabaseConfigurationService.SaveExistingConnection(connectionString);
            SetMessage(result.Message, result.Success ? "success" : "error");
            LogOperation(result.Success ? "existing_connection_saved" : "existing_connection_save_failed");
            if (result.Success)
            {
                ClearExistingProgress(true);
                btnTestExisting.Visible = false;
                btnSaveExisting.Visible = false;
                hfReloadAfterConfigurationSave.Value = "1";
            }
        }
        catch (ArgumentException exception)
        {
            btnSaveExisting.Visible = false;
            Session.Remove(TestedExistingConnectionKey);
            SetMessage(exception.Message, "error");
        }
    }

    protected void btnTestNew_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlNew.Visible || !AllowOperation("test_new")) return;
        try
        {
            string connectionString =
                BuildNewConnectionString("master", !submittedNewConnectionChanged);
            DatabaseSetupResult result =
                DatabaseConfigurationService.TestServerConnection(connectionString);
            if (result.Success)
            {
                Session[NewConnectionKey] = connectionString;
                Session[TestedNewConnectionKey] = HashConnectionString(connectionString, "master");
                Session.Remove(CreatedNewDatabaseKey);
                SetNewServerTestedState();
            }
            else
            {
                ClearNewProgress(true);
            }
            SetMessage(result.Message, result.Success ? "success" : "error");
            LogOperation(result.Success ? "new_database_test_succeeded" : "new_database_test_failed");
        }
        catch (ArgumentException exception)
        {
            ClearNewProgress(true);
            SetMessage(exception.Message, "error");
        }
        finally
        {
            txtNewPassword.Text = String.Empty;
        }
    }

    protected void btnCreateNew_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlNew.Visible || !AllowOperation("create_database")) return;
        if (submittedNewConnectionChanged)
        {
            ClearNewProgress(true);
            SetMessage("Les paramètres ont changé. Testez à nouveau le serveur avant de créer la base.", "warning");
            return;
        }
        try
        {
            string masterConnectionString = BuildNewConnectionString("master", true);
            string databaseName = txtNewDatabase.Text.Trim();
            string testedHash = Session[TestedNewConnectionKey] as string;
            if (String.IsNullOrEmpty(testedHash) ||
                !FixedTimeTokenEquals(testedHash, HashConnectionString(masterConnectionString, "master")))
            {
                ClearNewProgress(true);
                SetMessage("Testez le serveur avec ces paramètres avant de créer la base.", "warning");
                return;
            }

            string connectionString = BuildNewConnectionString(databaseName, true);
            Session.Remove(CreatedNewDatabaseKey);
            DatabaseSetupResult result =
                DatabaseConfigurationService.CreateAndInitialize(connectionString, databaseName);
            SetMessage(result.Message, result.Success ? "success" : "error");
            LogOperation(result.Success ? "new_database_created" : "new_database_creation_failed");
            if (result.Success)
            {
                Session[CreatedNewDatabaseKey] =
                    HashConnectionString(connectionString, databaseName);
                SetNewDatabaseCreatedState();
            }
            else
            {
                Session.Remove(CreatedNewDatabaseKey);
                SetNewServerTestedState();
            }
        }
        catch (ArgumentException exception)
        {
            Session.Remove(CreatedNewDatabaseKey);
            SetNewServerTestedState();
            SetMessage(exception.Message, "error");
        }
        finally
        {
            txtNewPassword.Text = String.Empty;
        }
    }

    protected void btnSaveNew_Click(object sender, EventArgs e)
    {
        if (!CanConfigure() || !pnlNew.Visible || !AllowOperation("save_new")) return;
        if (submittedNewConnectionChanged || submittedNewDatabaseChanged)
        {
            ClearNewProgress(submittedNewConnectionChanged);
            SetMessage("Les paramètres ont changé. Recommencez les étapes de validation avant l’enregistrement.", "warning");
            return;
        }
        if (!chkConfirmCreate.Checked)
        {
            SetMessage("Confirmez la création et l’initialisation avant d’enregistrer la configuration.", "warning");
            return;
        }

        try
        {
            string databaseName = txtNewDatabase.Text.Trim();
            string masterConnectionString = BuildNewConnectionString("master", true);
            string connectionString = BuildNewConnectionString(databaseName, true);
            string testedHash = Session[TestedNewConnectionKey] as string;
            string createdHash = Session[CreatedNewDatabaseKey] as string;
            if (String.IsNullOrEmpty(testedHash) ||
                !FixedTimeTokenEquals(testedHash, HashConnectionString(masterConnectionString, "master")) ||
                String.IsNullOrEmpty(createdHash) ||
                !FixedTimeTokenEquals(createdHash, HashConnectionString(connectionString, databaseName)))
            {
                Session.Remove(CreatedNewDatabaseKey);
                SetNewServerTestedState();
                SetMessage("Cette base n’a pas été créée et initialisée avec succès pour ces paramètres. Recommencez les étapes avant l’enregistrement.", "warning");
                return;
            }

            DatabaseSetupResult finalTest =
                DatabaseConfigurationService.TestConnection(connectionString, true);
            if (!finalTest.Success)
            {
                Session.Remove(CreatedNewDatabaseKey);
                SetNewServerTestedState();
                SetMessage(finalTest.Message, "error");
                LogOperation("new_database_final_test_failed");
                return;
            }

            DatabaseSetupResult result =
                DatabaseConfigurationService.SaveExistingConnection(connectionString);
            SetMessage(result.Success
                ? "La configuration de la nouvelle base a été enregistrée."
                : result.Message, result.Success ? "success" : "error");
            LogOperation(result.Success ? "new_database_configuration_saved" : "new_database_configuration_save_failed");
            if (result.Success)
            {
                ClearNewProgress(true);
                hfReloadAfterConfigurationSave.Value = "1";
            }
        }
        catch (ArgumentException exception)
        {
            Session.Remove(CreatedNewDatabaseKey);
            SetNewServerTestedState();
            SetMessage(exception.Message, "error");
        }
        finally
        {
            txtNewPassword.Text = String.Empty;
        }
    }

    private void ShowSetup()
    {
        pnlSetup.Visible = true;
        if (!IsPostBack)
        {
            pnlExisting.Visible = false;
            pnlNew.Visible = false;
            pnlExistingDatabases.Visible = false;
            btnTestExisting.Visible = false;
            btnSaveExisting.Visible = false;
            SetNewInitialState();
        }
        UpdateSqlCredentialVisibility();
    }

    private void SetNewInitialState()
    {
        pnlNewDatabaseStep.Style["display"] = "none";
        pnlNewConfirmationStep.Style["display"] = "none";
        btnTestNew.Style.Remove("display");
        btnCreateNew.Style["display"] = "none";
        btnSaveNew.Style["display"] = "none";
        txtNewDatabase.Enabled = true;
        chkConfirmCreate.Checked = false;
        hfNewConnectionChanged.Value = "0";
        hfNewDatabaseChanged.Value = "0";
    }

    private void SetNewServerTestedState()
    {
        pnlNewDatabaseStep.Style.Remove("display");
        pnlNewConfirmationStep.Style["display"] = "none";
        btnTestNew.Style["display"] = "none";
        btnCreateNew.Style.Remove("display");
        btnSaveNew.Style["display"] = "none";
        txtNewDatabase.Enabled = true;
        chkConfirmCreate.Checked = false;
        hfNewConnectionChanged.Value = "0";
        hfNewDatabaseChanged.Value = "0";
    }

    private void SetNewDatabaseCreatedState()
    {
        pnlNewDatabaseStep.Style.Remove("display");
        pnlNewConfirmationStep.Style.Remove("display");
        btnTestNew.Style["display"] = "none";
        btnCreateNew.Style["display"] = "none";
        btnSaveNew.Style.Remove("display");
        txtNewDatabase.Enabled = false;
        chkConfirmCreate.Checked = false;
        hfNewConnectionChanged.Value = "0";
        hfNewDatabaseChanged.Value = "0";
    }

    private void ClearNewProgress(bool clearConnection)
    {
        if (clearConnection)
            Session.Remove(NewConnectionKey);
        Session.Remove(TestedNewConnectionKey);
        Session.Remove(CreatedNewDatabaseKey);
        SetNewInitialState();
    }

    private void ShowLicenseError()
    {
        pnlLicenseError.Visible = true;
        pnlSetup.Visible = false;
        var licence = AuthHelper.GetLicenceInfo();
        litLicenseError.Text = HttpUtility.HtmlEncode(licence.IsExpired
            ? "La licence de l’application a expiré. La configuration de la base reste indisponible jusqu’au rétablissement de la licence."
            : "La licence de l’application est absente ou invalide. La configuration de la base n’est pas autorisée.");
    }

    private bool CanConfigure()
    {
        if (!postbackAllowed || !AuthHelper.GetLicenceInfo().IsValid)
            return false;

        DatabaseHealth health = DatabaseConnectionHelper.GetCachedHealth();
        if (health.IsConnected)
            return AuthHelper.IsAuthenticated(Context) &&
                   (AuthHelper.IsSuperAdmin() || AuthHelper.IsAdmin());

        if (IsLocalSetupRequest())
            return true;

        Response.StatusCode = 403;
        Response.TrySkipIisCustomErrors = true;
        return false;
    }

    private bool AllowOperation(string operation)
    {
        string key = operation + ":" + (Request.UserHostAddress ?? "local");
        if (AllowAttempt(key, 10, TimeSpan.FromMinutes(1)))
            return true;
        SetMessage("Trop d’opérations rapprochées. Attendez une minute avant de réessayer.", "warning");
        return false;
    }

    private bool IsLocalSetupRequest()
    {
        return Request.IsLocal &&
               String.IsNullOrEmpty(Request.Headers["X-Forwarded-For"]) &&
               String.IsNullOrEmpty(Request.Headers["Forwarded"]);
    }

    private static bool AllowAttempt(string key, int limit, TimeSpan window)
    {
        lock (RateLock)
        {
            DateTime now = DateTime.UtcNow;
            RateState state;
            if (!RateLimits.TryGetValue(key, out state) || now - state.WindowStarted >= window)
            {
                state = new RateState { WindowStarted = now, Count = 0 };
                RateLimits[key] = state;
            }
            if (state.Count >= limit)
                return false;
            state.Count++;
            return true;
        }
    }

    private string BuildExistingConnectionString(string databaseName, bool allowStoredCredentials)
    {
        string authentication = ddlAuthentication.SelectedValue;
        if (authentication != "sql" && authentication != "windows")
            throw new ArgumentException("Sélectionnez un mode d’authentification.");

        bool integratedSecurity = authentication == "windows";
        string username = submittedExistingUsername;
        string password = submittedExistingPassword;
        if (!integratedSecurity && allowStoredCredentials &&
            String.IsNullOrEmpty(password))
        {
            string storedConnectionString = Session[ExistingConnectionKey] as string;
            if (!String.IsNullOrEmpty(storedConnectionString))
            {
                SqlConnectionStringBuilder stored = new SqlConnectionStringBuilder(storedConnectionString);
                bool matchingServer = String.Equals(stored.DataSource, txtServer.Text.Trim(),
                    StringComparison.OrdinalIgnoreCase);
                bool matchingUser = String.IsNullOrWhiteSpace(username) ||
                    String.Equals(stored.UserID, username.Trim(), StringComparison.Ordinal);
                if (!stored.IntegratedSecurity && matchingServer && matchingUser)
                {
                    username = stored.UserID;
                    password = stored.Password;
                }
            }
        }

        return DatabaseConfigurationService.BuildConnectionString(
            txtServer.Text, String.Empty, databaseName, integratedSecurity, username,
            password, chkEncrypt.Checked, chkTrustCertificate.Checked);
    }

    private void BindExistingDatabaseOptions(List<string> databases)
    {
        ddlExistingDatabases.Items.Clear();
        ddlExistingDatabases.Items.Add(new ListItem("-- sélectionner une base --", String.Empty));
        foreach (string database in databases)
            ddlExistingDatabases.Items.Add(new ListItem(database, database));
    }

    private void ClearExistingProgress(bool clearConnection)
    {
        if (clearConnection)
            Session.Remove(ExistingConnectionKey);
        Session.Remove(ExistingDatabasesKey);
        Session.Remove(ExistingDatabasesFingerprintKey);
        Session.Remove(TestedExistingConnectionKey);
        BindExistingDatabaseOptions(new List<string>());
        pnlExistingDatabases.Visible = false;
        btnTestExisting.Visible = false;
        btnSaveExisting.Visible = false;
        hfExistingConnectionChanged.Value = "0";
        hfExistingDatabaseChanged.Value = "0";
    }

    private bool IsExistingDatabaseListCurrent(string masterConnectionString)
    {
        string expected = Session[ExistingDatabasesFingerprintKey] as string;
        return !String.IsNullOrEmpty(expected) &&
            FixedTimeTokenEquals(expected, HashConnectionString(masterConnectionString, String.Empty));
    }

    private bool IsListedExistingDatabase(string databaseName)
    {
        List<string> databases = Session[ExistingDatabasesKey] as List<string>;
        return databases != null && !String.IsNullOrEmpty(databaseName) &&
            databases.Contains(databaseName);
    }

    private string BuildNewConnectionString(string databaseName, bool allowStoredCredentials)
    {
        string authentication = ddlNewAuthentication.SelectedValue;
        if (authentication != "sql" && authentication != "windows")
            throw new ArgumentException("Sélectionnez un mode d’authentification.");

        bool integratedSecurity = authentication == "windows";
        string username = submittedNewUsername;
        string password = submittedNewPassword;
        if (!integratedSecurity && allowStoredCredentials && String.IsNullOrEmpty(password))
        {
            string storedConnectionString = Session[NewConnectionKey] as string;
            if (!String.IsNullOrEmpty(storedConnectionString))
            {
                SqlConnectionStringBuilder stored = new SqlConnectionStringBuilder(storedConnectionString);
                bool matchingServer = String.Equals(stored.DataSource, txtNewServer.Text.Trim(),
                    StringComparison.OrdinalIgnoreCase);
                bool matchingUser = String.IsNullOrWhiteSpace(username) ||
                    String.Equals(stored.UserID, username.Trim(), StringComparison.Ordinal);
                if (!stored.IntegratedSecurity && matchingServer && matchingUser)
                {
                    username = stored.UserID;
                    password = stored.Password;
                }
            }
        }

        return DatabaseConfigurationService.BuildConnectionString(
            txtNewServer.Text, String.Empty, databaseName,
            integratedSecurity, username, password, chkNewEncrypt.Checked,
            chkNewTrustCertificate.Checked);
    }

    private void UpdateSqlCredentialVisibility()
    {
        bool existingSql = ddlAuthentication.SelectedValue == "sql";
        txtUsername.Enabled = existingSql;
        txtPassword.Enabled = existingSql;
        bool newSql = ddlNewAuthentication.SelectedValue == "sql";
        txtNewUsername.Enabled = newSql;
        txtNewPassword.Enabled = newSql;
    }

    private bool ValidatePostback()
    {
        string expected = Session["DATABASE_SETUP_CSRF"] as string;
        string supplied = hfCsrf.Value;
        if (String.IsNullOrEmpty(expected) || !FixedTimeTokenEquals(expected, supplied))
        {
            SetMessage("La demande a expiré. Rechargez la page avant de réessayer.", "error");
            return false;
        }

        string origin = Request.Headers["Origin"];
        if (String.IsNullOrEmpty(origin))
            origin = Request.Headers["Referer"];
        if (!String.IsNullOrEmpty(origin))
        {
            Uri parsedOrigin;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out parsedOrigin) ||
                !String.Equals(parsedOrigin.Host, Request.Url.Host, StringComparison.OrdinalIgnoreCase) ||
                parsedOrigin.Port != Request.Url.Port)
            {
                SetMessage("La demande a été refusée car son origine n’est pas valide.", "error");
                return false;
            }
        }
        return true;
    }

    private string CreateCsrfToken()
    {
        byte[] bytes = new byte[32];
        using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            random.GetBytes(bytes);
        string token = Convert.ToBase64String(bytes);
        Session["DATABASE_SETUP_CSRF"] = token;
        return token;
    }

    private static bool FixedTimeTokenEquals(string expected, string supplied)
    {
        if (expected == null || supplied == null)
            return false;
        using (SHA256 sha = SHA256.Create())
        {
            byte[] a = sha.ComputeHash(Encoding.UTF8.GetBytes(expected));
            byte[] b = sha.ComputeHash(Encoding.UTF8.GetBytes(supplied));
            int difference = 0;
            for (int i = 0; i < a.Length; i++)
                difference |= a[i] ^ b[i];
            return difference == 0;
        }
    }

    private static string HashConnectionString(string connectionString, string databaseName)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(connectionString + "|" + databaseName));
            return Convert.ToBase64String(hash);
        }
    }

    private void SetMessage(string message, string type)
    {
        lblMessage.Text = HttpUtility.HtmlEncode(message);
        lblMessage.CssClass = "message-source " + type;
    }

    private void LogOperation(string operation)
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "App_Data", "database_configuration.log");
        string entry = String.Format("[{0:yyyy-MM-dd HH:mm:ss} UTC] {1}; IP={2}{3}",
            DateTime.UtcNow, operation, Request.UserHostAddress ?? "unknown", Environment.NewLine);
        try
        {
            File.AppendAllText(path, entry, Encoding.UTF8);
        }
        catch (IOException exception)
        {
            System.Diagnostics.Trace.TraceError("Database configuration audit log could not be written: {0}", exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            System.Diagnostics.Trace.TraceError("Database configuration audit log could not be written: {0}", exception.Message);
        }
    }
}
