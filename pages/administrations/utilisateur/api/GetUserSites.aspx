<%@ Page Language="C#" ResponseEncoding="utf-8" EnableSessionState="True" %>
<%@ Import Namespace="System.Collections.Generic" %>
<%@ Import Namespace="System.Data" %>
<%@ Import Namespace="System.Data.SqlClient" %>
<%@ Import Namespace="System.Web.Script.Serialization" %>

<script runat="server">
protected void Page_Load(object sender, EventArgs e)
{
    Response.ContentType = "application/json; charset=utf-8";
    Response.Cache.SetNoStore();

    if (!AuthHelper.RequireApiAuth(Context, 1))
    {
        Response.StatusCode = 403;
        WriteJson(new { success = false, message = "Accès non autorisé" });
        return;
    }

    int userId;
    if (!int.TryParse(Request.QueryString["userId"], out userId))
    {
        Response.StatusCode = 400;
        WriteJson(new { success = false, message = "Identifiant utilisateur invalide." });
        return;
    }

    try
    {
        var sites = new List<Dictionary<string, object>>();
        using (var connection = new SqlConnection(AuthHelper.ConnectionString))
        {
            connection.Open();
            if (userId > 0)
            {
                using (var command = new SqlCommand(
                    "SELECT ROLEID FROM dbo.USERS WHERE IDUSER = @id AND DELETION_AT IS NULL", connection))
                {
                    command.Parameters.Add("@id", SqlDbType.Int).Value = userId;
                    object role = command.ExecuteScalar();
                    if (role == null || role == DBNull.Value)
                    {
                        Response.StatusCode = 404;
                        WriteJson(new { success = false, message = "Utilisateur introuvable." });
                        return;
                    }
                    if (Convert.ToInt32(role) == 0 && AuthHelper.GetUserRole(Context) != 0)
                    {
                        Response.StatusCode = 403;
                        WriteJson(new { success = false, message = "Seul un SuperAdmin peut gérer ce compte." });
                        return;
                    }
                }
            }

            string sql = @"
                SELECT s.ID, s.CODE, s.NOM,
                       CASE WHEN usa.USER_ID IS NULL THEN CAST(0 AS bit) ELSE CAST(1 AS bit) END AS SELECTED
                FROM dbo.FSITE s
                LEFT JOIN dbo.USER_SITE_ACCESS usa
                    ON usa.SITE_ID = s.ID AND usa.USER_ID = @targetUserId
                WHERE s.ACTIVE = 1 AND s.DELETION_AT IS NULL
                  AND " + SiteAccessHelper.SiteScopeSql("s.ID", Context) + @"
                ORDER BY s.CODE";

            using (var command = new SqlCommand(sql, connection))
            {
                command.Parameters.Add("@targetUserId", SqlDbType.Int).Value = userId;
                SiteAccessHelper.AddSiteScopeParameter(command, Context);
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        sites.Add(new Dictionary<string, object>
                        {
                            { "ID", reader["ID"].ToString() },
                            { "CODE", reader["CODE"].ToString() },
                            { "NOM", reader["NOM"].ToString() },
                            { "SELECTED", Convert.ToBoolean(reader["SELECTED"]) }
                        });
                    }
                }
            }
        }

        WriteJson(new { success = true, sites = sites });
    }
    catch (Exception ex)
    {
        Response.StatusCode = 500;
        WriteJson(new { success = false, message = ex.Message });
    }
}

private void WriteJson(object value)
{
    Response.Write(new JavaScriptSerializer().Serialize(value));
}
</script>
