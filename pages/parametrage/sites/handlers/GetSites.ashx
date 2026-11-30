<%@ WebHandler Language="C#" Class="GetSites" %>
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.SessionState;

public class GetSites : IHttpHandler, IRequiresSessionState
{
    public void ProcessRequest(HttpContext ctx)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.Charset = "utf-8";
        ctx.Response.Cache.SetNoStore();

        if (!AuthHelper.RequireApiPermission(ctx, "sites"))
        {
            ctx.Response.StatusCode = 403;
            ctx.Response.Write("{\"success\":false,\"message\":\"Accès non autorisé\"}");
            return;
        }

        try
        {
            int page = Math.Max(1, Convert.ToInt32(ctx.Request.QueryString["page"] ?? "1"));
            int pageSize = Convert.ToInt32(ctx.Request.QueryString["pageSize"] ?? "10");
            if (pageSize <= 0) pageSize = 10;
            string search = (ctx.Request.QueryString["search"] ?? "").Trim();
            string status = (ctx.Request.QueryString["status"] ?? "").Trim();
            string sortField = (ctx.Request.QueryString["sort"] ?? "CODE").Trim();
            string sortOrder = (ctx.Request.QueryString["order"] ?? "ASC").Trim();

            string connStr = AuthHelper.ConnectionString;
            List<Dictionary<string, object>> sites = new List<Dictionary<string, object>>();
            int total = 0;

            using (SqlConnection conn = new SqlConnection(connStr))
            {
                conn.Open();

                string countSql = "SELECT COUNT(*) FROM FSITE s WHERE s.DELETION_AT IS NULL";
                string whereClause = " AND " + SiteAccessHelper.SiteScopeSql("s.ID", ctx);
                List<SqlParameter> parameters = new List<SqlParameter>();
                if (!SiteAccessHelper.IsUnrestricted(ctx))
                    parameters.Add(new SqlParameter("@siteAccessUserId", System.Data.SqlDbType.Int) { Value = AuthHelper.GetUserId(ctx) });

                if (!string.IsNullOrEmpty(search))
                {
                    whereClause += " AND (CODE LIKE @search OR NOM LIKE @search OR DESCRIPTION LIKE @search)";
                    parameters.Add(new SqlParameter("@search", "%" + search + "%"));
                }
                if (!string.IsNullOrEmpty(status))
                {
                    int active = Convert.ToInt32(status);
                    whereClause += " AND ACTIVE = @status";
                    parameters.Add(new SqlParameter("@status", active));
                }

                if (!string.IsNullOrEmpty(whereClause))
                    countSql += whereClause;

                using (SqlCommand cmd = new SqlCommand(countSql, conn))
                {
                    cmd.Parameters.AddRange(parameters.ToArray());
                    total = Convert.ToInt32(cmd.ExecuteScalar());
                }

                string orderBy = "ORDER BY " + SqlSafeSort(sortField) + " " + (sortOrder.ToUpper() == "DESC" ? "DESC" : "ASC");
                string selectSql = @"
                    SELECT s.ID, s.CODE, s.NOM, s.DESCRIPTION, s.EN_COURS, s.ACTIVE, s.CREATED_AT
                    FROM FSITE s
                    WHERE s.DELETION_AT IS NULL" + whereClause + @"
                    " + orderBy + @"
                    OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY";

                using (SqlCommand cmd = new SqlCommand(selectSql, conn))
                {
                    cmd.Parameters.AddRange(parameters.ToArray());
                    cmd.Parameters.AddWithValue("@offset", (page - 1) * pageSize);
                    cmd.Parameters.AddWithValue("@pageSize", pageSize);

                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            Dictionary<string, object> dict = new Dictionary<string, object>();
                            dict["ID"]          = reader["ID"].ToString();
                            dict["CODE"]        = reader["CODE"];
                            dict["NOM"]         = reader["NOM"];
                            dict["DESCRIPTION"] = reader["DESCRIPTION"] == DBNull.Value ? "" : reader["DESCRIPTION"].ToString();
                            dict["EN_COURS"]    = Convert.ToBoolean(reader["EN_COURS"]);
                            dict["ACTIVE"]      = Convert.ToBoolean(reader["ACTIVE"]);
                            sites.Add(dict);
                        }
                    }
                }
            }

            int totalPages = (int)Math.Ceiling((double)total / pageSize);
            var result = new
            {
                success = true,
                Sites = sites,
                total = total,
                totalPages = totalPages,
                page = page,
                pageSize = pageSize
            };

            ctx.Response.Write(new JavaScriptSerializer().Serialize(result));
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Write(new JavaScriptSerializer().Serialize(new { success = false, message = ex.Message.Replace("\"", "\\\"") }));
        }
    }

    private string SqlSafeSort(string field)
    {
        string upper = field.ToUpper();
        if (upper == "CODE" || upper == "NOM" || upper == "ACTIVE" || upper == "EN_COURS")
            return field;
        return "CODE";
    }

    public bool IsReusable
    {
        get { return false; }
    }
}
