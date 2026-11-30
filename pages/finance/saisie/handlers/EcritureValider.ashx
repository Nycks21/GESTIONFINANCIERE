<%@ WebHandler Language="C#" Class="EcritureValider" %>
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.SessionState;

public class EcritureValider : IHttpHandler, IRequiresSessionState
{
    // ⭐ Statuts cibles autorisés (BROUILLON ajouté pour permettre la dévalidation)
    private static readonly string[] VALID_TARGETS =
        { "BROUILLON", "A_VALIDER", "VALIDEE", "COMPTABILISEE", "ANNULEE" };

    // ⭐ Tolérance d'équilibre (en devise locale)
    private const decimal BALANCE_TOLERANCE = 0.01m;

    public void ProcessRequest(HttpContext ctx)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Charset = "utf-8";
        ctx.Response.Cache.SetNoStore();

        if (!AuthHelper.RequireCsrfSafePost(ctx, -1))
        { ctx.Response.StatusCode = 403; ctx.Response.Write(Json(false, "Accès non autorisé")); return; }
        if (!AuthHelper.HasPermission("saisie"))
        { ctx.Response.StatusCode = 403; ctx.Response.Write(Json(false, "Permission refusée")); return; }

        try
        {
            string json = new System.IO.StreamReader(ctx.Request.InputStream).ReadToEnd();
            var serializer = new JavaScriptSerializer();
            var data = serializer.Deserialize<Dictionary<string, object>>(json);
            if (data == null) { ctx.Response.Write(Json(false, "Corps invalide.")); return; }

            string id        = GetString(data, "id");
            string newStatut = (GetString(data, "statut") ?? "").Trim().ToUpperInvariant();

            Guid tmp;
            if (string.IsNullOrEmpty(id) || !Guid.TryParse(id, out tmp))
            { ctx.Response.Write(Json(false, "ID invalide.")); return; }

            if (Array.IndexOf(VALID_TARGETS, newStatut) < 0)
            { ctx.Response.Write(Json(false, "Statut cible invalide.")); return; }

            int userId = AuthHelper.GetUserId(ctx);
            string connStr = AuthHelper.ConnectionString;

            using (var conn = new SqlConnection(connStr))
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    try
                    {
                        // ─────────────────────────────────────────────
                        // 1) Lire l'état actuel de l'écriture
                        // ─────────────────────────────────────────────
                        string currentStatut;
                        decimal totalD, totalC;
                        bool isDeleted;
                        using (var cmd = new SqlCommand(
                            @"SELECT STATUT, TOTAL_DEBIT, TOTAL_CREDIT, DELETION_AT
                              FROM FECRITURE WHERE ID = @id AND " + SiteAccessHelper.SiteScopeSql("FECRITURE.SITE_ID", ctx), conn, tx))
                        {
                            cmd.Parameters.AddWithValue("@id", id);
                            SiteAccessHelper.AddSiteScopeParameter(cmd, ctx);
                            using (var r = cmd.ExecuteReader())
                            {
                                if (!r.Read()) throw new Exception("Écriture introuvable.");
                                currentStatut = r["STATUT"] == DBNull.Value ? "" : r["STATUT"].ToString();
                                totalD = r["TOTAL_DEBIT"]  == DBNull.Value ? 0m : Convert.ToDecimal(r["TOTAL_DEBIT"]);
                                totalC = r["TOTAL_CREDIT"] == DBNull.Value ? 0m : Convert.ToDecimal(r["TOTAL_CREDIT"]);
                                isDeleted = r["DELETION_AT"] != DBNull.Value;
                            }
                        }

                        if (isDeleted)
                            throw new Exception("Cette écriture est supprimée et ne peut plus changer de statut.");

                        // ⭐ No-op : déjà au bon statut
                        if (string.Equals(currentStatut, newStatut, StringComparison.OrdinalIgnoreCase))
                        {
                            ctx.Response.Write(Json(true, "Statut déjà à jour : " + newStatut));
                            return;
                        }

                        // ─────────────────────────────────────────────
                        // 2) Règles de validation (uniquement si target = VALIDEE)
                        // ─────────────────────────────────────────────
                        if (newStatut == "VALIDEE")
                        {
                            // 2a) Équilibre (avec tolérance, pas != sur decimal)
                            if (Math.Abs(totalD - totalC) > BALANCE_TOLERANCE)
                                throw new Exception(
                                    "Impossible de valider une écriture déséquilibrée " +
                                    "(débit = " + totalD.ToString("N2") +
                                    ", crédit = " + totalC.ToString("N2") + ").");

                            // 2b) Au moins 2 lignes
                            int lineCount;
                            using (var cmd = new SqlCommand(
                                "SELECT COUNT(*) FROM FECRITURE_LIGNE WHERE ECRITURE_ID = @id", conn, tx))
                            {
                                cmd.Parameters.AddWithValue("@id", id);
                                lineCount = Convert.ToInt32(cmd.ExecuteScalar());
                            }
                            if (lineCount < 2)
                                throw new Exception("Impossible de valider une écriture avec moins de 2 lignes.");
                        }

                        // ─────────────────────────────────────────────
                        // 3) ⭐ Protection lors d'une dévalidation
                        //    (VALIDEE/COMPTABILISEE → BROUILLON/A_VALIDER/ANNULEE)
                        //    → on ne peut pas dévalider si un lettrage ACTIF existe
                        // ─────────────────────────────────────────────
                        bool isDowngrade =
                            (string.Equals(currentStatut, "VALIDEE", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(currentStatut, "COMPTABILISEE", StringComparison.OrdinalIgnoreCase))
                            && (newStatut == "BROUILLON"
                                || newStatut == "A_VALIDER"
                                || newStatut == "ANNULEE");

                        if (isDowngrade)
                        {
                            int activeLettrages;
                            using (var cmd = new SqlCommand(@"
                                SELECT COUNT(*)
                                FROM FLETTRAGE_LIGNE fll
                                INNER JOIN FLETTRAGE f       ON f.ID  = fll.LETTRAGE_ID
                                INNER JOIN FECRITURE_LIGNE l ON l.ID  = fll.ECRITURE_LIGNE_ID
                                WHERE l.ECRITURE_ID = @id
                                  AND f.DELETION_AT IS NULL", conn, tx))
                            {
                                cmd.Parameters.AddWithValue("@id", id);
                                activeLettrages = Convert.ToInt32(cmd.ExecuteScalar());
                            }

                            if (activeLettrages > 0)
                                throw new Exception(
                                    "Impossible de dévalider : cette écriture contient " +
                                    activeLettrages + " lettrage(s) actif(s). " +
                                    "Annulez d'abord le lettrage dans le module de rapprochement.");
                        }

                        // ─────────────────────────────────────────────
                        // 4) Mise à jour
                        // ─────────────────────────────────────────────
                        using (var cmd = new SqlCommand(@"
                            UPDATE FECRITURE
                            SET STATUT = @s,
                                VALIDATED_BY = CASE WHEN @s = 'VALIDEE' THEN @u ELSE VALIDATED_BY END,
                                VALIDATED_AT = CASE WHEN @s = 'VALIDEE' THEN GETDATE() ELSE VALIDATED_AT END,
                                UPDATED_BY   = @u,
                                UPDATED_AT   = GETDATE()
                            WHERE ID = @id AND " + SiteAccessHelper.SiteScopeSql("FECRITURE.SITE_ID", ctx), conn, tx))
                        {
                            cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@s",  newStatut);
                            cmd.Parameters.AddWithValue("@u",  userId);
                            SiteAccessHelper.AddSiteScopeParameter(cmd, ctx);
                            if (cmd.ExecuteNonQuery() != 1)
                                throw new UnauthorizedAccessException("Vous n'êtes pas autorisé à modifier cette écriture.");
                        }

                        // ─────────────────────────────────────────────
                        // 5) Historique (non bloquant)
                        // ─────────────────────────────────────────────
                        try
                        {
                            using (var cmdLog = new SqlCommand(@"
                                INSERT INTO FECRITURE_HISTORIQUE
                                    (ECRITURE_ID, ACTION, STATUT_AVANT, STATUT_APRES, USER_ID, CREATED_AT)
                                VALUES (@eid, @act, @sa, @sp, @u, GETDATE())", conn, tx))
                            {
                                string action =
                                    string.Equals(newStatut, "VALIDEE", StringComparison.OrdinalIgnoreCase)
                                        ? "VALIDATION"
                                        : "CHANGEMENT_STATUT";
                                cmdLog.Parameters.AddWithValue("@eid", id);
                                cmdLog.Parameters.AddWithValue("@act", action);
                                cmdLog.Parameters.AddWithValue("@sa",  currentStatut ?? "");
                                cmdLog.Parameters.AddWithValue("@sp",  newStatut);
                                cmdLog.Parameters.AddWithValue("@u",   userId);
                                cmdLog.ExecuteNonQuery();
                            }
                        }
                        catch { /* historique non bloquant */ }

                        tx.Commit();
                    }
                    catch
                    {
                        try { tx.Rollback(); } catch { }
                        throw;
                    }
                }
            }

            ctx.Response.Write(Json(true, "Statut mis à jour : " + newStatut));
        }
        catch (UnauthorizedAccessException ex)
        {
            ctx.Response.StatusCode = 403;
            ctx.Response.Write(Json(false, ex.Message));
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(Json(false, ex.Message));
        }
    }

    private static string Json(bool success, string message)
    {
        return new JavaScriptSerializer().Serialize(new { success = success, message = message });
    }

    private static string GetString(Dictionary<string, object> data, string key)
    {
        return data.ContainsKey(key) && data[key] != null ? data[key].ToString() : null;
    }

    public bool IsReusable { get { return false; } }
}
