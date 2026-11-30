using System;
using System.Web;
using System.Web.UI;

public partial class balanceAuxi : Page
{
    protected void Page_Load(object sender, EventArgs e)
    {
        // ─── Session obligatoire ───
        if (Session["IDUSER"] == null && Session["USERNAME"] == null)
        {
            Response.Redirect("~/Default.aspx");
            return;
        }

        // 2) Contrôle de permission fine (signature à un seul argument)
        if (!AuthHelper.HasPermission("saisie"))
        {
            Response.Redirect("~/pages/error/Error500.aspx", false);
            Context.ApplicationInstance.CompleteRequest();
            return;
        }

        // ─── Vérifier la permission "saisie" ───
        try
        {
            if (!AuthHelper.HasPermission("saisie"))
            {
                Response.Redirect("~/pages/administrations/utilisateur/NoAccess.aspx");
                return;
            }
        }
        catch
        {
            // Fallback : ne pas bloquer si le helper échoue
        }
    }
}
