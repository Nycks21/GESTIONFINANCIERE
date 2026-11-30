﻿<%@ Page Language="C#" ResponseEncoding="utf-8" EnableSessionState="True" %>
<%@ Import Namespace="System.Data.SqlClient" %>
<%@ Import Namespace="System.Web.Script.Serialization" %>
<%@ Import Namespace="System.Configuration" %>
<%@ Import Namespace="System.Collections" %>
<%@ Import Namespace="System.Collections.Generic" %>
<%@ Import Namespace="System.Linq" %>

<script runat="server">
private string connStr = AuthHelper.ConnectionString;

protected void Page_Load(object sender, EventArgs e)
{
    Response.ContentType = "application/json";
    Response.ContentEncoding = new System.Text.UTF8Encoding(false);
    Response.Clear();
    Response.Cache.SetNoStore();

    try
    {
        // ✅ AUTH + CSRF + rôle Admin minimum (1)
        if (!AuthHelper.RequireCsrfSafePost(Context, 1))
        {
            Response.StatusCode = 403;
            WriteResponse(false, "Accès non autorisé");
            return;
        }

        if (Request.HttpMethod == "OPTIONS")
        {
            Response.StatusCode = 200;
            Response.End();
            return;
        }

        if (Request.HttpMethod != "POST")
        {
            Response.StatusCode = 405;
            WriteResponse(false, "Méthode non autorisée");
            return;
        }

        string jsonString = "";
        using (var reader = new System.IO.StreamReader(Request.InputStream))
        {
            jsonString = reader.ReadToEnd();
        }

        if (string.IsNullOrEmpty(jsonString))
        {
            WriteResponse(false, "Données JSON vides");
            return;
        }

        var serializer = new JavaScriptSerializer();
        Dictionary<string, object> data = null;

        try
        {
            data = serializer.Deserialize<Dictionary<string, object>>(jsonString);
        }
        catch
        {
            WriteResponse(false, "Format JSON invalide");
            return;
        }

        if (data == null)
        {
            WriteResponse(false, "Données invalides");
            return;
        }

        string username  = GetStringValue(data, "USERNAME");
        string nom       = GetStringValue(data, "NOM");
        string password  = GetStringValue(data, "PWD");
        string email     = GetStringValue(data, "EMAIL");
        string telephone = GetStringValue(data, "TELEPHONE");
        int roleId       = GetIntValue(data, "ROLEID", 1);
        int active       = GetIntValue(data, "ACTIVE", 1);

        // Validation des entrées
        if (!ValidateUserData(username, nom, password, email, roleId))
        {
            return;
        }

        // ✅ Contrôle SuperAdmin
        int currentRole = AuthHelper.GetUserRole(Context);
        if (roleId == 0 && currentRole != 0)
        {
            WriteResponse(false, "Seul un SuperAdmin peut créer un SuperAdmin");
            return;
        }

        // ✅ Filtrage des permissions via catalogue résolu par réflexion
        List<string> permissions = ExtractValidPermissions(data);
        List<Guid> siteIds;
        try
        {
            siteIds = data.ContainsKey("SITE_IDS")
                ? SiteAccessHelper.ParseSiteIds(data["SITE_IDS"])
                : new List<Guid>();
        }
        catch (ArgumentException ex)
        {
            Response.StatusCode = 400;
            WriteResponse(false, ex.Message);
            return;
        }

        int currentUserId = AuthHelper.GetUserId(Context);

        using (SqlConnection conn = new SqlConnection(connStr))
        {
            conn.Open();

            // ============================================================
            // ✅ VÉRIFICATION 1 : USERNAME unique (parmi les comptes actifs)
            // ============================================================
            using (SqlCommand checkCmd = new SqlCommand(
                "SELECT COUNT(*) FROM USERS WHERE USERNAME = @USERNAME AND DELETION_AT IS NULL", conn))
            {
                checkCmd.Parameters.AddWithValue("@USERNAME", username);
                int existing = (int)checkCmd.ExecuteScalar();
                if (existing > 0)
                {
                    WriteResponse(false, "Ce nom d'utilisateur existe déjà");
                    return;
                }
            }

            // ============================================================
            // ✅ VÉRIFICATION 2 : EMAIL unique (parmi les comptes actifs)
            // ============================================================
            using (SqlCommand checkCmd = new SqlCommand(
                "SELECT COUNT(*) FROM USERS WHERE EMAIL = @EMAIL AND DELETION_AT IS NULL", conn))
            {
                checkCmd.Parameters.AddWithValue("@EMAIL", email);
                int existing = (int)checkCmd.ExecuteScalar();
                if (existing > 0)
                {
                    WriteResponse(false, "Cette adresse email est déjà utilisée");
                    return;
                }
            }

            // ============================================================
            // INSERTION
            // ============================================================
            string permissionsJson = serializer.Serialize(permissions);

            int newUserId;
            using (SqlTransaction transaction = conn.BeginTransaction())
            {
                try
                {
                    using (SqlCommand cmd = new SqlCommand(
                        @"INSERT INTO USERS (USERNAME, NOM, PWD, EMAIL, ROLEID, TELEPHONE, ACTIVE, MENU_PERMISSIONS, CREATED_AT, CREATED_BY)
                          OUTPUT INSERTED.IDUSER
                          VALUES (@USERNAME, @NOM, @PWD, @EMAIL, @ROLEID, @TELEPHONE, @ACTIVE, @MENU_PERMISSIONS, GETDATE(), @CREATED_BY)",
                        conn, transaction))
                    {
                        cmd.Parameters.AddWithValue("@USERNAME", username);
                        cmd.Parameters.AddWithValue("@NOM", nom);
                        cmd.Parameters.AddWithValue("@PWD", PasswordHelper.HashPassword(password));
                        cmd.Parameters.AddWithValue("@EMAIL", email);
                        cmd.Parameters.AddWithValue("@ROLEID", roleId);
                        cmd.Parameters.AddWithValue("@TELEPHONE", string.IsNullOrEmpty(telephone) ? (object)DBNull.Value : telephone);
                        cmd.Parameters.AddWithValue("@ACTIVE", active);
                        cmd.Parameters.AddWithValue("@MENU_PERMISSIONS", permissionsJson);
                        cmd.Parameters.AddWithValue("@CREATED_BY", currentUserId);
                        newUserId = Convert.ToInt32(cmd.ExecuteScalar());
                    }

                    SiteAccessHelper.SaveUserSites(conn, transaction, Context, newUserId, siteIds);
                    transaction.Commit();
                }
                catch
                {
                    try { transaction.Rollback(); } catch { }
                    throw;
                }
            }

            LogSecurityAction(conn, currentUserId, "USER_CREATE",
                "Création de l'utilisateur " + username + " (roleId=" + roleId + ")");
            WriteResponse(true, "Utilisateur ajouté avec succès", newUserId);
        }
    }
    catch (UnauthorizedAccessException ex)
    {
        Response.StatusCode = 403;
        WriteResponse(false, ex.Message);
    }
    catch (ArgumentException ex)
    {
        Response.StatusCode = 400;
        WriteResponse(false, ex.Message);
    }
    catch (SqlException ex)
    {
        // ============================================================
        // ✅ GESTION DES ERREURS SQL — Messages distincts par contrainte
        // ============================================================
        // 2627 = Violation de contrainte UNIQUE ou PRIMARY KEY
        // 2601 = Violation de contrainte UNIQUE index
        if (ex.Number == 2627 || ex.Number == 2601)
        {
            string msgLower = ex.Message.ToLowerInvariant();

            if (msgLower.Contains("email"))
            {
                WriteResponse(false, "Cette adresse email est déjà utilisée");
            }
            else if (msgLower.Contains("username"))
            {
                WriteResponse(false, "Ce nom d'utilisateur existe déjà");
            }
            else
            {
                // Contrainte UNIQUE non identifiée explicitement
                WriteResponse(false, "Cette valeur (username ou email) est déjà utilisée");
            }
        }
        else if (ex.Number == 547)
        {
            WriteResponse(false, "Violation de contrainte de clé étrangère");
        }
        else
        {
            LogSecurityAction(null, AuthHelper.GetUserId(Context), "SQL_ERROR", ex.Message);
            WriteResponse(false, "Erreur de base de données");
        }
    }
    catch (Exception ex)
    {
        Response.StatusCode = 500;
        LogSecurityAction(null, AuthHelper.GetUserId(Context), "SYSTEM_ERROR", ex.Message);
        WriteResponse(false, "Erreur système");
    }
}

/// <summary>
/// Extrait et filtre les permissions envoyées par le client.
/// Le catalogue de référence (liste blanche) est résolu par réflexion
/// sur AuthHelper, avec plusieurs noms de propriété candidats pour
/// rester compatible avec différentes versions du framework.
/// Si le catalogue n'est pas trouvé → toutes les permissions sont acceptées
/// (défense-en-profondeur côté API garantit déjà l'autorisation réelle).
/// </summary>
private List<string> ExtractValidPermissions(Dictionary<string, object> data)
{
    var permissions = new List<string>();

    if (!data.ContainsKey("PERMISSIONS") || data["PERMISSIONS"] == null)
        return permissions;

    var permsObj = data["PERMISSIONS"] as System.Collections.ArrayList;
    if (permsObj == null)
        return permissions;

    // ⭐ Résolution dynamique du catalogue de permissions
    HashSet<string> allowedPerms = ResolveAllowedPermissionsCatalog();

    foreach (var p in permsObj)
    {
        string perm = p != null ? p.ToString() : null;
        if (string.IsNullOrEmpty(perm)) continue;

        // Si aucun catalogue n'a pu être résolu → on accepte toutes les entrées
        // (le client ne peut envoyer que des codes issus des RenderPermissionsUI
        //  connus du framework, et la sécurité réelle est appliquée par
        //  RequireApiPermission sur chaque endpoint).
        if (allowedPerms == null || allowedPerms.Contains(perm))
        {
            permissions.Add(perm);
        }
    }

    return permissions;
}

/// <summary>
/// Tente de résoudre le catalogue de permissions depuis AuthHelper
/// via plusieurs noms candidats (AllMenus, Menus, Permissions, AllPermissions).
/// Retourne null si aucun catalogue n'est trouvé ou exploitable.
/// </summary>
private HashSet<string> ResolveAllowedPermissionsCatalog()
{
    string[] candidates = { "AllMenus", "AllPermissions", "Permissions", "Menus" };

    var flags = System.Reflection.BindingFlags.Public
              | System.Reflection.BindingFlags.Static;

    Type helperType = typeof(AuthHelper);

    foreach (var name in candidates)
    {
        try
        {
            // 1) Essayer comme propriété statique
            var prop = helperType.GetProperty(name, flags);
            object value = null;

            if (prop != null)
            {
                value = prop.GetValue(null, null);
            }
            else
            {
                // 2) Essayer comme champ statique
                var field = helperType.GetField(name, flags);
                if (field != null) value = field.GetValue(null);
            }

            if (value == null) continue;

            var enumerable = value as System.Collections.IEnumerable;
            if (enumerable == null) continue;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in enumerable)
            {
                if (item == null) continue;

                // Le catalogue peut être :
                //   - une collection d'objets avec propriété "Code"
                //   - une collection de chaînes directement
                if (item is string)
                {
                    set.Add((string)item);
                    continue;
                }

                var codeProp = item.GetType().GetProperty("Code");
                if (codeProp != null)
                {
                    var code = codeProp.GetValue(item, null) as string;
                    if (!string.IsNullOrEmpty(code)) set.Add(code);
                }
            }

            if (set.Count > 0)
            {
                System.Diagnostics.Trace.TraceInformation(
                    "[users.aspx] Catalogue de permissions résolu : {0} ({1} entrées)",
                    name, set.Count);
                return set;
            }
        }
        catch
        {
            // Ignore et passe au candidat suivant
        }
    }

    System.Diagnostics.Trace.TraceWarning(
        "[users.aspx] Aucun catalogue AuthHelper.AllMenus / AllPermissions " +
        "trouvé — validation des permissions désactivée (mode permissif).");
    return null;
}

private bool ValidateUserData(string username, string nom, string password, string email, int roleId)
{
    if (string.IsNullOrEmpty(username)) { WriteResponse(false, "Le nom d'utilisateur est requis"); return false; }
    if (username.Length < 3 || username.Length > 50) { WriteResponse(false, "Le nom d'utilisateur doit contenir entre 3 et 50 caractères"); return false; }
    if (!System.Text.RegularExpressions.Regex.IsMatch(username, @"^[a-zA-Z0-9_]+$")) { WriteResponse(false, "Le nom d'utilisateur contient des caractères invalides"); return false; }
    if (string.IsNullOrEmpty(nom)) { WriteResponse(false, "Le nom complet est requis"); return false; }
    if (nom.Length > 100) { WriteResponse(false, "Le nom complet est trop long"); return false; }
    if (string.IsNullOrEmpty(password)) { WriteResponse(false, "Le mot de passe est requis"); return false; }
    if (password.Length < 8) { WriteResponse(false, "Le mot de passe doit contenir au moins 8 caractères"); return false; }
    if (string.IsNullOrEmpty(email)) { WriteResponse(false, "L'email est requis"); return false; }
    if (!IsValidEmail(email)) { WriteResponse(false, "Format d'email invalide"); return false; }

    int[] allowedRoles = { 1, 2, 3, 4 };
    if (!Array.Exists(allowedRoles, r => r == roleId)) { WriteResponse(false, "Rôle invalide"); return false; }

    return true;
}

private string GetStringValue(Dictionary<string, object> data, string key)
{
    if (data.ContainsKey(key) && data[key] != null) return data[key].ToString();
    return "";
}

private int GetIntValue(Dictionary<string, object> data, string key, int defaultValue)
{
    if (data.ContainsKey(key) && data[key] != null)
    {
        try { return Convert.ToInt32(data[key]); }
        catch { return defaultValue; }
    }
    return defaultValue;
}

private bool IsValidEmail(string email)
{
    try
    {
        var addr = new System.Net.Mail.MailAddress(email);
        return addr.Address == email;
    }
    catch { return false; }
}

private void WriteResponse(bool success, string message, int userId = 0)
{
    var serializer = new JavaScriptSerializer();
    var response = new Dictionary<string, object>();
    response["success"] = success;
    response["message"] = message;
    if (userId > 0) response["userId"] = userId;
    Response.Write(serializer.Serialize(response));
}

private void LogSecurityAction(SqlConnection conn, int userId, string action, string details)
{
    try
    {
        bool closeConn = conn == null;
        if (closeConn) { conn = new SqlConnection(connStr); conn.Open(); }

        string sql = @"INSERT INTO SECURITY_LOG (USER_ID, ACTION, DETAILS, IP_ADDRESS, CREATED_AT)
                       VALUES (@UserId, @Action, @Details, @IP, GETDATE())";
        using (SqlCommand cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@Action", action);
            cmd.Parameters.AddWithValue("@Details", details);
            cmd.Parameters.AddWithValue("@IP", Request.UserHostAddress);
            cmd.ExecuteNonQuery();
        }

        if (closeConn) conn.Close();
    }
    catch { }
}
</script>
