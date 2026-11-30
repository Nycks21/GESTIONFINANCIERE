<%@ WebHandler Language="C#" Class="JournalEdit" %>
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.SessionState;

public class JournalEdit : IHttpHandler, IRequiresSessionState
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

            string id = GetString(data, "id");
            Guid tmpGuid;
            if (string.IsNullOrEmpty(id) || !Guid.TryParse(id, out tmpGuid))
            { ctx.Response.Write("{\"success\":false,\"message\":\"ID invalide.\"}"); return; }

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
            if (string.IsNullOrEmpty(code))    { ctx.Response.Write("{\"success\":false,\"message\":\"Code obligatoire.\"}"); return; }
            if (string.IsNullOrEmpty(libelle)) { ctx.Response.Write("{\"success\":false,\"message\":\"Libellé obligatoire.\"}"); return; }

            string[] validTypes = { "ACHATS", "VENTES", "BANQUE", "CAISSE", "OPERATIONS_DIVERSES", "JUSTIFICATION" };
            if (Array.IndexOf(validTypes, type) < 0)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Type de journal invalide.\"}"); return; }

            // 🆕 Validation catégorie
            if (categorie != 1 && categorie != 2)
            { ctx.Response.Write("{\"success\":false,\"message\":\"Catégorie invalide.\"}"); return; }

            if (categorie == 2)
            {
                // Trésorerie : compte obligatoire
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
                // OD : aucun compte
                cptBanque = null;
                planOrder = 0;
            }

            int userId = AuthHelper.GetUserId(ctx);
            string connStr = AuthHelper.ConnectionString;

            using (var conn = new SqlConnection(connStr))
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    try
                    {
                        using (var cmdEx = new SqlCommand(
                            @"SELECT COUNT(1) FROM FJOURNAL j
                              WHERE j.ID = @id AND j.DELETION_AT IS NULL
                                AND EXISTS (
                                    SELECT 1 FROM FJOURNAL_SITE js
                                    WHERE js.JOURNAL_ID = j.ID
                                      AND " + SiteAccessHelper.SiteScopeSql("js.SITE_ID", ctx) + ")", conn, tx))
                        {
                            cmdEx.Parameters.AddWithValue("@id", id);
                            SiteAccessHelper.AddSiteScopeParameter(cmdEx, ctx);
                            if (Convert.ToInt32(cmdEx.ExecuteScalar()) == 0)
                                throw new UnauthorizedAccessException("Vous n'êtes pas autorisé à modifier ce journal.");
                        }

                        if (!SiteAccessHelper.IsUnrestricted(ctx))
                        {
                            using (var cmdOtherSites = new SqlCommand(@"
                                SELECT COUNT(*)
                                FROM FJOURNAL_SITE js
                                WHERE js.JOURNAL_ID = @id
                                  AND NOT EXISTS (
                                      SELECT 1 FROM USER_SITE_ACCESS usa
                                      WHERE usa.USER_ID = @userId AND usa.SITE_ID = js.SITE_ID
                                  )", conn, tx))
                            {
                                cmdOtherSites.Parameters.AddWithValue("@id", id);
                                cmdOtherSites.Parameters.AddWithValue("@userId", AuthHelper.GetUserId(ctx));
                                if (Convert.ToInt32(cmdOtherSites.ExecuteScalar()) > 0)
                                    throw new UnauthorizedAccessException("Ce journal est aussi associé à des sites que vous ne pouvez pas gérer.");
                            }
                        }

                        using (var cmdDup = new SqlCommand(@"
                            SELECT COUNT(1) FROM FJOURNAL
                            WHERE CODE = @code AND ID <> @id AND DELETION_AT IS NULL", conn, tx))
                        {
                            cmdDup.Parameters.AddWithValue("@code", code);
                            cmdDup.Parameters.AddWithValue("@id", id);
                            if (Convert.ToInt32(cmdDup.ExecuteScalar()) > 0)
                                throw new Exception("Ce code est utilisé par un autre journal.");
                        }

                        string siteAssociation;
                        var siteIds = GetSelectedSiteIds(conn, tx, siteCodes, out siteAssociation, ctx);
                        string sql = @"
                            UPDATE FJOURNAL
                            SET CODE = @code,
                                LIBELLE = @lib,
                                TYPE_JOURNAL = @type,
                                CATEGORIE_JOURNAL = @categorie,
                                MONNAIE_ID = @monnaie,
                                COMPTE_BANQUE_ID = @cptBanque,
                                PLAN_ORDER = @planOrder,
                                PREFIXE_NUMERO = @prefixe,
                                ACTIVE = @active,
                                UPDATED_BY = @userId,
                                UPDATED_AT = GETDATE()
                            WHERE ID = @id AND DELETION_AT IS NULL";

                        using (var cmd = new SqlCommand(sql, conn, tx))
                        {
                            cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@code", code);
                            cmd.Parameters.AddWithValue("@lib", libelle);
                            cmd.Parameters.AddWithValue("@type", type);
                            cmd.Parameters.AddWithValue("@categorie", categorie);   // 🆕
                            cmd.Parameters.AddWithValue("@monnaie", string.IsNullOrEmpty(monnaieId) ? (object)DBNull.Value : monnaieId);
                            cmd.Parameters.AddWithValue("@cptBanque", string.IsNullOrEmpty(cptBanque) ? (object)DBNull.Value : cptBanque);
                            cmd.Parameters.AddWithValue("@planOrder", planOrder > 0 ? (object)planOrder : DBNull.Value);
                            cmd.Parameters.AddWithValue("@prefixe", string.IsNullOrEmpty(prefixe) ? (object)DBNull.Value : prefixe);
                            cmd.Parameters.AddWithValue("@active", active ? 1 : 0);
                            cmd.Parameters.AddWithValue("@userId", userId);
                            cmd.ExecuteNonQuery();
                        }

                        using (var cmdDel = new SqlCommand(
                            "DELETE FROM FJOURNAL_SITE WHERE JOURNAL_ID = @jid", conn, tx))
                        {
                            cmdDel.Parameters.AddWithValue("@jid", id);
                            cmdDel.ExecuteNonQuery();
                        }

                        foreach (var sid in siteIds)
                        {
                            using (var cmdIns = new SqlCommand(@"
                                INSERT INTO FJOURNAL_SITE (JOURNAL_ID, SITE_ID, CREATED_BY, CREATED_AT)
                                VALUES (@jid, @sid, @uid, GETDATE())", conn, tx))
                            {
                                cmdIns.Parameters.AddWithValue("@jid", id);
                                cmdIns.Parameters.AddWithValue("@sid", sid);
                                cmdIns.Parameters.AddWithValue("@uid", userId);
                                cmdIns.ExecuteNonQuery();
                            }
                        }

                        using (var cmdSiteAssociation = new SqlCommand(@"
                            UPDATE FJOURNAL
                            SET SITE_ASSOCIE = @siteAssociation
                            WHERE ID = @id AND DELETION_AT IS NULL", conn, tx))
                        {
                            cmdSiteAssociation.Parameters.AddWithValue("@id", id);
                            cmdSiteAssociation.Parameters.AddWithValue("@siteAssociation",
                                string.IsNullOrEmpty(siteAssociation) ? (object)DBNull.Value : siteAssociation);
                            cmdSiteAssociation.ExecuteNonQuery();
                        }

                        try
                        {
                            string ip = ctx.Request.UserHostAddress ?? "";
                            using (var cmdLog = new SqlCommand(@"
                                INSERT INTO SECURITY_LOG (USER_ID, ACTION, DETAILS, IP_ADDRESS, CREATED_AT)
                                VALUES (@uid, 'JOURNAL_EDIT', @det, @ip, GETDATE())", conn, tx))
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
            { success = true, message = "Journal modifié avec succès." }));
        }
        catch (UnauthorizedAccessException ex)
        {
            ctx.Response.StatusCode = 403;
            ctx.Response.Write(new JavaScriptSerializer().Serialize(new { success = false, message = ex.Message }));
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
