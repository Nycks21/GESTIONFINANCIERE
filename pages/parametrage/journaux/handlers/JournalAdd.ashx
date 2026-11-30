<%@ WebHandler Language="C#" Class="JournalAdd" %>
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.SessionState;

public class JournalAdd : IHttpHandler, IRequiresSessionState
{
    public void ProcessRequest(HttpContext ctx)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.Charset = "utf-8";
        ctx.Response.Cache.SetNoStore();

        if (!AuthHelper.RequireCsrfSafePost(ctx, -1))
        { ctx.Response.StatusCode = 403; ctx.Response.Write("{\"success\":false,\"message\":\"Accès non autorisé\"}"); return; }
        if (!AuthHelper.HasPermission("journaux"))
        { ctx.Response.StatusCode = 403; ctx.Response.Write("{\"success\":false,\"message\":\"Permission refusée\"}"); return; }

        try
        {
            string json = new System.IO.StreamReader(ctx.Request.InputStream).ReadToEnd();
            var serializer = new JavaScriptSerializer();
            var data = serializer.Deserialize<Dictionary<string, object>>(json);
            if (data == null) { ctx.Response.Write("{\"success\":false,\"message\":\"Corps invalide.\"}"); return; }

            string code          = (GetString(data, "code") ?? "").Trim().ToUpperInvariant();
            string libelle       = (GetString(data, "libelle") ?? "").Trim();
            string type          = (GetString(data, "typeJournal") ?? "").Trim().ToUpperInvariant();
            string monnaieId     = GetString(data, "monnaieId");
            string cptBanque     = GetString(data, "compteBanqueId");
            int    planOrder     = GetInt(data, "planOrder", 0);
            int    categorie     = GetInt(data, "categorieJournal", 1);      // 🆕
            string prefixe       = (GetString(data, "prefixeNumero") ?? "").Trim().ToUpperInvariant();
            bool   active        = GetBool(data, "active", true);
            var    siteCodes     = GetStringList(data, "siteCodes");

            if (siteCodes.Count == 0)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Sélectionnez au moins un site.\"}"); return; }
            if (string.IsNullOrEmpty(code) || code.Length > 20)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Code obligatoire (max 20).\"}"); return; }
            if (string.IsNullOrEmpty(libelle))
            { ctx.Response.Write("{\"success\":false,\"message\":\"Libellé obligatoire.\"}"); return; }

            string[] validTypes = { "ACHATS", "VENTES", "BANQUE", "CAISSE", "OPERATIONS_DIVERSES", "JUSTIFICATION" };
            if (Array.IndexOf(validTypes, type) < 0)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Type de journal invalide.\"}"); return; }

            // 🆕 Validation catégorie
            if (categorie != 1 && categorie != 2)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Catégorie invalide (1=OD, 2=Trésorerie).\"}"); return; }

            Guid tmpGuid;

            if (categorie == 2)
            {
                // ─── Trésorerie : compte obligatoire ───
                if (string.IsNullOrEmpty(cptBanque) || !Guid.TryParse(cptBanque, out tmpGuid))
                { ctx.Response.Write("{\"success\":false,\"message\":\"Compte comptable obligatoire pour un journal de trésorerie.\"}"); return; }
                if (planOrder < 1 || planOrder > 10)
                { ctx.Response.Write("{\"success\":false,\"message\":\"Plan du compte invalide.\"}"); return; }

                string tableName = AuthHelperPlan.GetPlanTableName(planOrder);
                string connStrChk = AuthHelper.ConnectionString;
                using (var cnChk = new SqlConnection(connStrChk))
                {
                    cnChk.Open();
                    string sqlChk = "SELECT COUNT(1) FROM " + tableName +
                        " WHERE ID = @id AND ACTIVE = 1 AND DELETION_AT IS NULL";
                    using (var cmdChk = new SqlCommand(sqlChk, cnChk))
                    {
                        cmdChk.Parameters.AddWithValue("@id", cptBanque);
                        if (Convert.ToInt32(cmdChk.ExecuteScalar()) == 0)
                        { ctx.Response.Write("{\"success\":false,\"message\":\"Compte introuvable ou inactif.\"}"); return; }
                    }
                }
            }
            else
            {
                // ─── OD : aucun compte toléré ───
                cptBanque = null;
                planOrder = 0;
            }

            int userId = AuthHelper.GetUserId(ctx);
            string connStr = AuthHelper.ConnectionString;
            string newId = Guid.NewGuid().ToString();

            using (var conn = new SqlConnection(connStr))
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    try
                    {
                        using (var cmdCheck = new SqlCommand(
                            "SELECT COUNT(1) FROM FJOURNAL WHERE CODE = @code AND DELETION_AT IS NULL", conn, tx))
                        {
                            cmdCheck.Parameters.AddWithValue("@code", code);
                            if (Convert.ToInt32(cmdCheck.ExecuteScalar()) > 0)
                                throw new Exception("Ce code de journal existe déjà.");
                        }

                        string siteAssociation;
                        var siteIds = GetSelectedSiteIds(conn, tx, siteCodes, out siteAssociation, ctx);
                        string sqlInsert = @"
                            INSERT INTO FJOURNAL
                                (ID, CODE, LIBELLE, TYPE_JOURNAL, CATEGORIE_JOURNAL,
                                 MONNAIE_ID, COMPTE_BANQUE_ID, PLAN_ORDER, SITE_ASSOCIE,
                                 PREFIXE_NUMERO, DERNIER_NUMERO, ACTIVE,
                                 CREATED_BY, CREATED_AT)
                            VALUES
                                (@id, @code, @lib, @type, @categorie,
                                 @monnaie, @cptBanque, @planOrder, @siteAssociation,
                                 @prefixe, 0, @active,
                                 @userId, GETDATE())";

                        using (var cmd = new SqlCommand(sqlInsert, conn, tx))
                        {
                            cmd.Parameters.AddWithValue("@id", newId);
                            cmd.Parameters.AddWithValue("@code", code);
                            cmd.Parameters.AddWithValue("@lib", libelle);
                            cmd.Parameters.AddWithValue("@type", type);
                            cmd.Parameters.AddWithValue("@categorie", categorie);   // 🆕
                            cmd.Parameters.AddWithValue("@monnaie", string.IsNullOrEmpty(monnaieId) ? (object)DBNull.Value : monnaieId);
                            cmd.Parameters.AddWithValue("@cptBanque", string.IsNullOrEmpty(cptBanque) ? (object)DBNull.Value : cptBanque);
                            cmd.Parameters.AddWithValue("@planOrder", planOrder > 0 ? (object)planOrder : DBNull.Value);
                            cmd.Parameters.AddWithValue("@siteAssociation",
                                string.IsNullOrEmpty(siteAssociation) ? (object)DBNull.Value : siteAssociation);
                            cmd.Parameters.AddWithValue("@prefixe", string.IsNullOrEmpty(prefixe) ? (object)DBNull.Value : prefixe);
                            cmd.Parameters.AddWithValue("@active", active ? 1 : 0);
                            cmd.Parameters.AddWithValue("@userId", userId);
                            cmd.ExecuteNonQuery();
                        }

                        foreach (var sid in siteIds)
                        {
                            using (var cmdJs = new SqlCommand(@"
                                INSERT INTO FJOURNAL_SITE (JOURNAL_ID, SITE_ID, CREATED_BY, CREATED_AT)
                                VALUES (@jid, @sid, @uid, GETDATE())", conn, tx))
                            {
                                cmdJs.Parameters.AddWithValue("@jid", newId);
                                cmdJs.Parameters.AddWithValue("@sid", sid);
                                cmdJs.Parameters.AddWithValue("@uid", userId);
                                cmdJs.ExecuteNonQuery();
                            }
                        }

                        using (var cmdSiteAssociation = new SqlCommand(@"
                            UPDATE FJOURNAL
                            SET SITE_ASSOCIE = @siteAssociation
                            WHERE ID = @id", conn, tx))
                        {
                            cmdSiteAssociation.Parameters.AddWithValue("@id", newId);
                            cmdSiteAssociation.Parameters.AddWithValue("@siteAssociation",
                                string.IsNullOrEmpty(siteAssociation) ? (object)DBNull.Value : siteAssociation);
                            cmdSiteAssociation.ExecuteNonQuery();
                        }

                        try
                        {
                            string ip = ctx.Request.UserHostAddress ?? "";
                            using (var cmdLog = new SqlCommand(@"
                                INSERT INTO SECURITY_LOG (USER_ID, ACTION, DETAILS, IP_ADDRESS, CREATED_AT)
                                VALUES (@uid, 'JOURNAL_ADD', @det, @ip, GETDATE())", conn, tx))
                            {
                                cmdLog.Parameters.AddWithValue("@uid", userId);
                                cmdLog.Parameters.AddWithValue("@det",
                                    code + " - " + libelle + " (" + type + "/CAT" + categorie + ") / sites: " + siteCodes.Count);
                                cmdLog.Parameters.AddWithValue("@ip", ip);
                                cmdLog.ExecuteNonQuery();
                            }
                        }
                        catch { }

                        tx.Commit();
                    }
                    catch
                    {
                        try { tx.Rollback(); } catch { }
                        throw;
                    }
                }
            }

            ctx.Response.Write(serializer.Serialize(new
            {
                success = true,
                id = newId,
                message = "Journal ajouté avec succès (" + code + ")."
            }));
        }
        catch (SqlException sqlEx)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(new JavaScriptSerializer().Serialize(new
            { success = false, message = "SQL Error " + sqlEx.Number + " : " + sqlEx.Message }));
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(new JavaScriptSerializer().Serialize(new
            { success = false, message = ex.Message }));
        }
    }

    private string GetString(Dictionary<string, object> data, string key)
    { return data.ContainsKey(key) && data[key] != null ? data[key].ToString() : null; }
    private int GetInt(Dictionary<string, object> data, string key, int def)
    {
        int v;
        if (data.ContainsKey(key) && data[key] != null && int.TryParse(data[key].ToString(), out v))
            return v;
        return def;
    }
    private bool GetBool(Dictionary<string, object> data, string key, bool def)
    {
        if (data.ContainsKey(key) && data[key] != null)
        {
            bool v; if (bool.TryParse(data[key].ToString(), out v)) return v;
            string s = data[key].ToString().Trim();
            if (s == "1" || s == "true") return true;
            if (s == "0" || s == "false") return false;
        }
        return def;
    }
    private List<string> GetStringList(Dictionary<string, object> data, string key)
    {
        var result = new List<string>();
        if (!data.ContainsKey(key) || data[key] == null) return result;
        object rawValue = data[key];
        var values = rawValue as System.Collections.IEnumerable;
        if (values == null || rawValue is string)
        {
            string value = rawValue.ToString().Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(value)) result.Add(value);
            return result;
        }
        foreach (var item in values)
        {
            if (item == null) continue;
            string value = item.ToString().Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(value))
                throw new Exception("Code de site invalide.");
            if (!result.Contains(value)) result.Add(value);
        }
        return result;
    }

    private List<Guid> GetSelectedSiteIds(SqlConnection conn, SqlTransaction tx, List<string> siteCodes,
        out string siteAssociation, HttpContext ctx)
    {
        siteAssociation = null;
        var siteIds = new List<Guid>();
        if (siteCodes.Count == 0) return siteIds;

        var parameters = new List<string>();
        using (var cmd = new SqlCommand())
        {
            cmd.Connection = conn;
            cmd.Transaction = tx;
            for (int i = 0; i < siteCodes.Count; i++)
            {
                string parameter = "@code" + i;
                parameters.Add(parameter);
                cmd.Parameters.AddWithValue(parameter, siteCodes[i]);
            }

            cmd.CommandText = @"
                SELECT ID, CODE
                FROM FSITE
                WHERE CODE IN (" + string.Join(",", parameters.ToArray()) + @")
                  AND ACTIVE = 1
                  AND DELETION_AT IS NULL
                  AND " + SiteAccessHelper.SiteScopeSql("FSITE.ID", ctx) + @"
                ORDER BY CODE";
            SiteAccessHelper.AddSiteScopeParameter(cmd, ctx);

            var codes = new List<string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    siteIds.Add(Guid.Parse(reader["ID"].ToString()));
                    codes.Add(reader["CODE"].ToString());
                }
            }

            if (codes.Count != siteCodes.Count)
                throw new Exception("Un ou plusieurs sites sont invalides ou inactifs.");

            siteAssociation = string.Join(", ", codes.ToArray());
            return siteIds;
        }
    }

    public bool IsReusable { get { return false; } }
}
