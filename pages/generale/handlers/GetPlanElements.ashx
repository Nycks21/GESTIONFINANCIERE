<%@ WebHandler Language="C#" Class="GetPlanElements" %>
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.SessionState;

public class GetPlanElements : IHttpHandler, IRequiresSessionState
{
    public void ProcessRequest(HttpContext ctx)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.Charset = "utf-8";
        ctx.Response.Cache.SetNoStore();

        try
        {
            if (!AuthHelper.RequireApiPermission(ctx, "generale"))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.Write("{\"success\":false,\"message\":\"Accès non autorisé\"}");
                return;
            }
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(JsonError("Erreur permission : " + ex.Message));
            return;
        }

        try
        {
            int ordre;
            if (!int.TryParse(ctx.Request.QueryString["planOrder"], out ordre) || ordre < 1 || ordre > 10)
            {
                ctx.Response.Write("{\"success\":false,\"message\":\"planOrder invalide (1..10).\"}");
                return;
            }

            string tableName = AuthHelperPlan.GetPlanTableName(ordre);
            string connStr = AuthHelper.ConnectionString;
            Dictionary<string, object> plan = null;
            var elements = new List<Dictionary<string, object>>();

            using (SqlConnection conn = new SqlConnection(connStr))
            {
                conn.Open();

                // Charge les métadonnées du plan
                string sqlPlan = @"
                    SELECT ORDRE, CODE, NOM, NIVEAU, PLAN_TYPE_CODE,
                           (SELECT NOM FROM FPLAN_TYPE WHERE CODE = PLAN_TYPE_CODE) AS TYPE_NOM,
                           ACTIVE
                    FROM FPLAN_HEADER WHERE ORDRE = @o";
                using (SqlCommand cmd = new SqlCommand(sqlPlan, conn))
                {
                    cmd.Parameters.AddWithValue("@o", ordre);
                    using (SqlDataReader r = cmd.ExecuteReader())
                    {
                        if (r.Read())
                        {
                            plan = new Dictionary<string, object>();
                            plan["ORDRE"]           = Convert.ToInt32(r["ORDRE"]);
                            plan["CODE"]            = ReadString(r, "CODE");
                            plan["NOM"]             = ReadString(r, "NOM");
                            plan["NIVEAU"]          = Convert.ToInt32(r["NIVEAU"]);
                            plan["PLAN_TYPE_CODE"]  = ReadString(r, "PLAN_TYPE_CODE");
                            plan["TYPE_NOM"]        = ReadString(r, "TYPE_NOM");
                            plan["ACTIVE"]          = ReadBool(r, "ACTIVE", true);
                        }
                    }
                }

                if (plan == null)
                {
                    ctx.Response.Write("{\"success\":false,\"message\":\"Plan introuvable.\"}");
                    return;
                }

                // ⭐ LETTRABLE ajouté au SELECT pour rester aligné avec PlanElementSave
                //    (règle métier : LETTRABLE = EST_AUXILIAIRE, centralisée côté save).
                // ⚠️ RESTREINDRE_IMPUT_TRESO doit exister sur PLAN1..PLAN10
                //    (migration requise, cf. résumé final). Si la colonne manque,
                //    le handler lèvera un SQL Error explicite (invalid column).
                string sqlEl = @"
                    SELECT ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE, LETTRABLE,
                           RESTREINDRE_IMPUT_TRESO,
                           CASE WHEN EXISTS (
                               SELECT 1 FROM " + tableName + @" c
                               WHERE c.PARENT_ID = t.ID AND c.DELETION_AT IS NULL
                           ) THEN 1 ELSE 0 END AS HAS_CHILDREN
                    FROM " + tableName + @" t
                    WHERE t.DELETION_AT IS NULL
                    ORDER BY t.NIVEAU, t.ORDRE, t.CODE";

                using (SqlCommand cmd = new SqlCommand(sqlEl, conn))
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var e = new Dictionary<string, object>();

                        // ⭐ Toutes les lectures passent par des helpers DB-safe
                        //    (DBNull toléré, valeurs par défaut cohérentes).
                        bool estAux = ReadBool(r, "EST_AUXILIAIRE", false);

                        // ⭐ Cohérence LETTRABLE ↔ EST_AUXILIAIRE : si la colonne
                        //    LETTRABLE est NULL (anciennes lignes post-migration),
                        //    on retombe sur EST_AUXILIAIRE au lieu de planter.
                        bool lettrable = ReadBool(r, "LETTRABLE", estAux);

                        e["ID"]              = r["ID"].ToString();
                        e["CODE"]            = ReadString(r, "CODE");
                        e["LIBELLE"]         = ReadString(r, "LIBELLE");
                        e["PARENT_ID"]       = r["PARENT_ID"] == DBNull.Value ? null : r["PARENT_ID"].ToString();
                        e["NIVEAU"]          = Convert.ToInt32(r["NIVEAU"]);
                        e["ORDRE"]           = Convert.ToInt32(r["ORDRE"]);
                        e["TYPE_ELEMENT"]    = string.IsNullOrEmpty(ReadString(r, "TYPE_ELEMENT"))
                                                    ? "DETAIL"
                                                    : ReadString(r, "TYPE_ELEMENT");
                        e["NATURE"]          = ReadString(r, "NATURE");
                        e["ACTIVE"]          = ReadBool(r, "ACTIVE", true);
                        e["EST_AUXILIAIRE"]  = estAux;
                        e["LETTRABLE"]       = lettrable;
                        e["RESTREINDRE_IMPUT_TRESO"] = ReadBool(r, "RESTREINDRE_IMPUT_TRESO", false);
                        e["HAS_CHILDREN"]    = Convert.ToInt32(r["HAS_CHILDREN"]) == 1;

                        elements.Add(e);
                    }
                }
            }

            ctx.Response.Write(new JavaScriptSerializer().Serialize(new
            {
                success = true,
                plan = plan,
                elements = elements
            }));
        }
        catch (SqlException sqlEx)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(JsonError("SQL Error " + sqlEx.Number + " : " + sqlEx.Message));
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(JsonError(ex.Message));
        }
    }

    // ═══════════════════════════════════════════════════════════
    // Helpers DB-safe : DBNull toléré, jamais d'exception
    // ═══════════════════════════════════════════════════════════

    /// <summary>Lit une chaîne, retourne "" si DBNull.</summary>
    private static string ReadString(IDataRecord r, string col)
    {
        object v = r[col];
        return (v == null || v == DBNull.Value) ? "" : v.ToString();
    }

    /// <summary>
    /// Lit un booléen compatible SQL Server (BIT) et JavaScript (0/1/true/false).
    /// Retourne <paramref name="def"/> si la colonne est NULL.
    /// </summary>
    private static bool ReadBool(IDataRecord r, string col, bool def)
    {
        object v = r[col];
        if (v == null || v == DBNull.Value) return def;

        // Cas typique : BIT SQL Server → bool natif
        if (v is bool) return (bool)v;

        // Cas convertible : 0/1 (int, byte, short, long) ou "true"/"false"/"1"/"0"
        try
        {
            if (v is byte)  return (byte)v  != 0;
            if (v is short) return (short)v != 0;
            if (v is int)   return (int)v   != 0;
            if (v is long)  return (long)v  != 0;

            string s = v.ToString().Trim();
            if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase))  return true;
            if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;

            // Dernier recours : Convert.ToBoolean
            return Convert.ToBoolean(v);
        }
        catch
        {
            return def;
        }
    }

    private string JsonError(string msg)
    {
        return new JavaScriptSerializer().Serialize(new
        { success = false, message = msg ?? "Erreur inconnue" });
    }

    public bool IsReusable { get { return false; } }
}
