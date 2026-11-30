using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Web;

public static class SiteAccessHelper
{
    public static bool IsUnrestricted(HttpContext context)
    {
        return AuthHelper.IsSuperAdmin();
    }

    public static string SiteScopeSql(string siteIdExpression, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(siteIdExpression))
            throw new ArgumentException("Expression de site requise.", "siteIdExpression");
        if (IsUnrestricted(context)) return "1 = 1";

        return @"EXISTS (
            SELECT 1
            FROM dbo.USER_SITE_ACCESS usa_scope
            INNER JOIN dbo.FSITE site_scope ON site_scope.ID = usa_scope.SITE_ID
            WHERE usa_scope.USER_ID = @siteAccessUserId
              AND usa_scope.SITE_ID = " + siteIdExpression + @"
              AND site_scope.ACTIVE = 1
              AND site_scope.DELETION_AT IS NULL
        )";
    }

    public static void AddSiteScopeParameter(SqlCommand command, HttpContext context)
    {
        if (!IsUnrestricted(context))
            command.Parameters.Add("@siteAccessUserId", SqlDbType.Int).Value = AuthHelper.GetUserId(context);
    }

    public static List<Guid> GetManageableSiteIds(
        SqlConnection connection,
        SqlTransaction transaction,
        HttpContext context)
    {
        var result = new List<Guid>();
        string sql = IsUnrestricted(context)
            ? @"SELECT ID FROM dbo.FSITE WITH (HOLDLOCK) WHERE ACTIVE = 1 AND DELETION_AT IS NULL"
            : @"SELECT s.ID
                FROM dbo.FSITE s WITH (HOLDLOCK)
                INNER JOIN dbo.USER_SITE_ACCESS usa WITH (HOLDLOCK) ON usa.SITE_ID = s.ID
                WHERE usa.USER_ID = @userId
                  AND s.ACTIVE = 1 AND s.DELETION_AT IS NULL";

        using (var command = new SqlCommand(sql, connection, transaction))
        {
            if (!IsUnrestricted(context))
                command.Parameters.Add("@userId", SqlDbType.Int).Value = AuthHelper.GetUserId(context);
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) result.Add(reader.GetGuid(0));
            }
        }
        return result;
    }

    public static bool CanAccessSite(
        SqlConnection connection,
        SqlTransaction transaction,
        HttpContext context,
        Guid siteId)
    {
        if (IsUnrestricted(context)) return true;

        using (var command = new SqlCommand(@"
            SELECT COUNT(1)
            FROM dbo.USER_SITE_ACCESS usa WITH (HOLDLOCK)
            INNER JOIN dbo.FSITE s WITH (HOLDLOCK) ON s.ID = usa.SITE_ID
            WHERE usa.USER_ID = @userId AND usa.SITE_ID = @siteId
              AND s.ACTIVE = 1 AND s.DELETION_AT IS NULL", connection, transaction))
        {
            command.Parameters.Add("@userId", SqlDbType.Int).Value = AuthHelper.GetUserId(context);
            command.Parameters.Add("@siteId", SqlDbType.UniqueIdentifier).Value = siteId;
            return Convert.ToInt32(command.ExecuteScalar()) > 0;
        }
    }

    public static bool JournalSupportsSite(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid journalId,
        Guid siteId)
    {
        using (var command = new SqlCommand(@"
            SELECT COUNT(1)
            FROM dbo.FJOURNAL j
            INNER JOIN dbo.FJOURNAL_SITE js WITH (HOLDLOCK) ON js.JOURNAL_ID = j.ID
            INNER JOIN dbo.FSITE s WITH (HOLDLOCK) ON s.ID = js.SITE_ID
            WHERE j.ID = @journalId AND js.SITE_ID = @siteId
              AND j.ACTIVE = 1 AND j.DELETION_AT IS NULL
              AND s.ACTIVE = 1 AND s.DELETION_AT IS NULL", connection, transaction))
        {
            command.Parameters.Add("@journalId", SqlDbType.UniqueIdentifier).Value = journalId;
            command.Parameters.Add("@siteId", SqlDbType.UniqueIdentifier).Value = siteId;
            return Convert.ToInt32(command.ExecuteScalar()) > 0;
        }
    }

    public static void SaveUserSites(
        SqlConnection connection,
        SqlTransaction transaction,
        HttpContext context,
        int targetUserId,
        IEnumerable<Guid> requestedSiteIds)
    {
        var manageableIds = new HashSet<Guid>(GetManageableSiteIds(connection, transaction, context));
        var requestedIds = new HashSet<Guid>();
        foreach (Guid siteId in requestedSiteIds)
        {
            if (!manageableIds.Contains(siteId))
                throw new UnauthorizedAccessException("Vous ne pouvez pas attribuer un site auquel vous n'avez pas accès.");
            requestedIds.Add(siteId);
        }

        using (var command = new SqlCommand(IsUnrestricted(context)
            ? "DELETE FROM dbo.USER_SITE_ACCESS WHERE USER_ID = @targetUserId"
            : @"DELETE target_access
                FROM dbo.USER_SITE_ACCESS target_access
                WHERE target_access.USER_ID = @targetUserId
                  AND EXISTS (
                      SELECT 1 FROM dbo.USER_SITE_ACCESS manager_access
                      WHERE manager_access.USER_ID = @managerUserId
                        AND manager_access.SITE_ID = target_access.SITE_ID
                  )", connection, transaction))
        {
            command.Parameters.Add("@targetUserId", SqlDbType.Int).Value = targetUserId;
            if (!IsUnrestricted(context))
                command.Parameters.Add("@managerUserId", SqlDbType.Int).Value = AuthHelper.GetUserId(context);
            command.ExecuteNonQuery();
        }

        foreach (Guid siteId in requestedIds)
        {
            using (var command = new SqlCommand(@"
                INSERT INTO dbo.USER_SITE_ACCESS (USER_ID, SITE_ID, ASSIGNED_BY)
                VALUES (@userId, @siteId, @assignedBy)", connection, transaction))
            {
                command.Parameters.Add("@userId", SqlDbType.Int).Value = targetUserId;
                command.Parameters.Add("@siteId", SqlDbType.UniqueIdentifier).Value = siteId;
                command.Parameters.Add("@assignedBy", SqlDbType.Int).Value = AuthHelper.GetUserId(context);
                command.ExecuteNonQuery();
            }
        }
    }

    public static List<Guid> ParseSiteIds(object value)
    {
        var result = new List<Guid>();
        if (value == null) return result;

        var items = value as System.Collections.IEnumerable;
        if (items == null || value is string || value is System.Collections.IDictionary)
            throw new ArgumentException("La liste des sites est invalide.");

        var seen = new HashSet<Guid>();
        foreach (object item in items)
        {
            Guid siteId;
            if (item == null || !Guid.TryParse(item.ToString(), out siteId))
                throw new ArgumentException("Un identifiant de site est invalide.");
            if (seen.Add(siteId)) result.Add(siteId);
        }
        return result;
    }
}
