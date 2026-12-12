<%@ Page Language="C#" AutoEventWireup="true" CodeFile="ConfigurationBDD.aspx.cs" Inherits="ConfigurationBDD" EnableViewStateMac="true" ValidateRequest="true" %>
<!DOCTYPE html>
<html lang="fr">
<head runat="server">
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <meta name="color-scheme" content="light dark" />
    <meta http-equiv="Cache-Control" content="no-cache, no-store, must-revalidate" />
    <title>Configuration de la base de données — GESTION FINANCIERE</title>
    <script>
        (function () {
            try {
                var theme = localStorage.getItem('theme');
                if (theme === 'dark' || localStorage.getItem('darkMode') === 'true')
                    document.documentElement.className += ' dark-mode';
            } catch (e) { }
        }());
    </script>
    <style>
        :root { color-scheme: light; --bg:#f3f6fb; --surface:#fff; --text:#17243a; --muted:#5e6b7e; --line:#dce3ed; --primary:#175cd3; --soft:#edf4ff; --danger:#a4262c; --success:#067647; }
        :root.dark-mode, body.dark-mode { color-scheme: dark; --bg:#111827; --surface:#1f2937; --text:#f3f4f6; --muted:#b7c1d0; --line:#374151; --primary:#7aa7ff; --soft:#26364f; --danger:#ff8f91; --success:#6ce9a6; }
        @media (prefers-color-scheme: dark) {
            :root:not(.light-mode) { color-scheme:dark; --bg:#111827; --surface:#1f2937; --text:#f3f4f6; --muted:#b7c1d0; --line:#374151; --primary:#7aa7ff; --soft:#26364f; --danger:#ff8f91; --success:#6ce9a6; }
        }
        * { box-sizing:border-box; }
        html, body { min-height:100%; margin:0; background:var(--bg); color:var(--text); font:15px/1.5 "Segoe UI",Arial,sans-serif; }
        body { transition:none; }
        .shell { width:min(1040px, calc(100% - 32px)); margin:38px auto; }
        .header { display:flex; align-items:center; gap:16px; margin-bottom:24px; }
        .header img { width:64px; height:64px; object-fit:contain; border-radius:14px; background:var(--surface); }
        h1 { margin:0; font-size:clamp(23px,4vw,32px); letter-spacing:-.4px; }
        .subtitle { margin:5px 0 0; color:var(--muted); }
        .message-source { display:none !important; }
        .loading { padding:13px 16px; margin:16px 0; border:1px solid var(--line); border-radius:12px; background:var(--surface); color:var(--muted); }
        .cards { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:16px; margin:20px 0; }
        .card { background:var(--surface); border:1px solid var(--line); border-radius:16px; padding:22px; box-shadow:0 8px 26px rgba(16,24,40,.06); }
        .card h2 { margin:0 0 8px; font-size:19px; }
        .hint { color:var(--muted); }
        .form-panel { margin-top:16px; }
        .fields { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:14px; }
        .field { display:flex; flex-direction:column; gap:6px; min-width:0; }
        .field.full { grid-column:1/-1; }
        label { font-size:13px; font-weight:650; }
        input[type=text], input[type=password], input[type=email], select { width:100%; padding:11px 12px; border:1px solid var(--line); border-radius:9px; background:var(--bg); color:var(--text); font:inherit; }
        input:focus, select:focus { outline:2px solid var(--primary); outline-offset:1px; }
        .check { display:flex; align-items:center; gap:9px; color:var(--muted); }
        .actions { display:flex; flex-wrap:wrap; gap:10px; margin-top:18px; }
        .button { display:inline-flex; justify-content:center; align-items:center; min-height:42px; border:1px solid transparent; border-radius:9px; padding:9px 15px; background:var(--primary); color:#fff; font:600 14px "Segoe UI",Arial,sans-serif; text-decoration:none; cursor:pointer; }
        .button.secondary { background:var(--soft); color:var(--text); border-color:var(--line); }
        .button:disabled { opacity:.6; cursor:wait; }
        .hidden { display:none; }
        .security { margin-top:22px; font-size:13px; color:var(--muted); }
        @media (max-width:700px) { .shell { margin:20px auto; } .cards,.fields { grid-template-columns:1fr; } .field.full { grid-column:auto; } .card p { min-height:0; } }
    </style>
    <script src="pages/_assets/js/sweetalert2.all.min.js?v=<%=AuthHelper.Version %>"></script>
    <script>
        var setupInProgress = false;
        function beginSetup(button) {
            if (!button) return true;
            if (setupInProgress) return false;
            setupInProgress = true;
            var buttons = document.querySelectorAll('input[type=submit],button');
            for (var i = 0; i < buttons.length; i++)
                if (buttons[i] !== button) buttons[i].disabled = true;
            var progress = document.getElementById('operationLoading');
            if (progress) progress.hidden = false;
            return true;
        }
        function toast(message, type) {
            if (!message) return;
            Swal.fire({
                toast: true,
                position: 'top-end',
                icon: type || 'info',
                title: message,
                showConfirmButton: false,
                timer: 8000,
                timerProgressBar: true
            });
        }
        function showServerNotifications() {
            var message = document.getElementById('<%=lblMessage.ClientID%>');
            if (message && message.textContent) {
                var classes = message.className || '';
                var type = classes.indexOf('success') >= 0 ? 'success' :
                    (classes.indexOf('error') >= 0 ? 'error' :
                    (classes.indexOf('warning') >= 0 ? 'warning' : 'info'));
                toast(message.textContent, type);
                var reloadAfterSave = document.getElementById('<%=hfReloadAfterConfigurationSave.ClientID%>');
                if (type === 'success' && reloadAfterSave && reloadAfterSave.value === '1')
                    window.setTimeout(function () { window.location.reload(); }, 1800);
            }
            var license = document.getElementById('<%=pnlLicenseError.ClientID%>');
            if (license && license.textContent)
                toast(license.textContent.trim(), 'error');
        }
        function setDatabaseStepVisible(visible) {
            var panel = document.getElementById('<%=pnlExistingDatabases.ClientID%>');
            var test = document.getElementById('<%=btnTestExisting.ClientID%>');
            var save = document.getElementById('<%=btnSaveExisting.ClientID%>');
            if (panel) panel.style.display = visible ? '' : 'none';
            if (test) test.style.display = visible ? '' : 'none';
            if (!visible && save) save.style.display = 'none';
        }
        function existingConnectionChanged() {
            var changed = document.getElementById('<%=hfExistingConnectionChanged.ClientID%>');
            if (changed) changed.value = '1';
            setDatabaseStepVisible(false);
        }
        function existingDatabaseChanged() {
            var changed = document.getElementById('<%=hfExistingDatabaseChanged.ClientID%>');
            if (changed) changed.value = '1';
            var save = document.getElementById('<%=btnSaveExisting.ClientID%>');
            if (save) save.style.display = 'none';
        }
        function newConnectionChanged() {
            var changed = document.getElementById('<%=hfNewConnectionChanged.ClientID%>');
            var databaseStep = document.getElementById('<%=pnlNewDatabaseStep.ClientID%>');
            var confirmationStep = document.getElementById('<%=pnlNewConfirmationStep.ClientID%>');
            var test = document.getElementById('<%=btnTestNew.ClientID%>');
            var create = document.getElementById('<%=btnCreateNew.ClientID%>');
            var save = document.getElementById('<%=btnSaveNew.ClientID%>');
            if (changed) changed.value = '1';
            if (databaseStep) databaseStep.style.display = 'none';
            if (confirmationStep) confirmationStep.style.display = 'none';
            if (test) test.style.display = '';
            if (create) create.style.display = 'none';
            if (save) save.style.display = 'none';
        }
        function newDatabaseChanged() {
            var changed = document.getElementById('<%=hfNewDatabaseChanged.ClientID%>');
            var confirmationStep = document.getElementById('<%=pnlNewConfirmationStep.ClientID%>');
            var create = document.getElementById('<%=btnCreateNew.ClientID%>');
            var save = document.getElementById('<%=btnSaveNew.ClientID%>');
            var confirmation = document.getElementById('<%=chkConfirmCreate.ClientID%>');
            if (changed) changed.value = '1';
            if (confirmationStep) confirmationStep.style.display = 'none';
            if (create) create.style.display = '';
            if (save) save.style.display = 'none';
            if (confirmation) confirmation.checked = false;
        }
        function updateCredentialInputs() {
            var mode = document.getElementById('<%=ddlAuthentication.ClientID%>');
            var username = document.getElementById('<%=txtUsername.ClientID%>');
            var password = document.getElementById('<%=txtPassword.ClientID%>');
            if (mode && username && password) {
                var enabled = mode.value === 'sql';
                document.getElementById('existingSqlUsernameField').style.display = enabled ? '' : 'none';
                document.getElementById('existingSqlPasswordField').style.display = enabled ? '' : 'none';
                username.disabled = !enabled;
                password.disabled = !enabled;
                username.required = enabled;
                password.required = enabled;
            }

            var newMode = document.getElementById('<%=ddlNewAuthentication.ClientID%>');
            var newUsername = document.getElementById('<%=txtNewUsername.ClientID%>');
            var newPassword = document.getElementById('<%=txtNewPassword.ClientID%>');
            if (newMode && newUsername && newPassword) {
                var newSql = newMode.value === 'sql';
                document.getElementById('newSqlUsernameField').style.display = newSql ? '' : 'none';
                document.getElementById('newSqlPasswordField').style.display = newSql ? '' : 'none';
                newUsername.disabled = !newSql;
                newPassword.disabled = !newSql;
                newUsername.required = newSql;
                newPassword.required = newSql;
            }
        }
        function confirmCreate(button) {
            if (setupInProgress) return false;
            Swal.fire({
                title: 'Créer cette base ?',
                text: 'Une base existante ne sera jamais écrasée.',
                icon: 'warning',
                showCancelButton: true,
                confirmButtonText: 'Créer la base',
                cancelButtonText: 'Annuler'
            }).then(function (result) {
                if (result.isConfirmed && beginSetup(button))
                    __doPostBack(button.name, '');
            });
            return false;
        }
        document.addEventListener('DOMContentLoaded', function () {
            showServerNotifications();
            updateCredentialInputs();
        });
    </script>
</head>
<body>
    <form id="form1" runat="server" novalidate="novalidate">
        <asp:HiddenField ID="hfCsrf" runat="server" />
        <asp:HiddenField ID="hfReloadAfterConfigurationSave" runat="server" Value="0" />
        <main class="shell">
            <header class="header">
                <img src="img/Logo1.png" alt="Logo GESTION FINANCIERE" />
                <div>
                    <h1>Configuration de la base de données</h1>
                    <p class="subtitle">Rétablissez ou configurez la connexion SQL Server de l’application.</p>
                </div>
            </header>

            <asp:Panel ID="pnlLicenseError" runat="server" Visible="false" CssClass="message-source">
                <asp:Literal ID="litLicenseError" runat="server" />
            </asp:Panel>

            <asp:Panel ID="pnlSetup" runat="server" Visible="false">
                <asp:Label ID="lblMessage" runat="server" CssClass="message-source" />
                <p id="operationLoading" class="loading" hidden role="status" aria-live="polite">Opération en cours, veuillez patienter…</p>
                <asp:HiddenField ID="hfExistingConnectionChanged" runat="server" Value="0" />
                <asp:HiddenField ID="hfExistingDatabaseChanged" runat="server" Value="0" />
                <asp:HiddenField ID="hfNewConnectionChanged" runat="server" Value="0" />
                <asp:HiddenField ID="hfNewDatabaseChanged" runat="server" Value="0" />
                <div class="cards">
                    <section class="card">
                        <h2>Base de données existante</h2>
                        <asp:Button ID="btnShowExisting" runat="server" CssClass="button secondary" Text="Base de données existante" OnClick="btnShowExisting_Click" />
                    </section>
                    <section class="card">
                        <h2>Nouvelle installation</h2>
                        <asp:Button ID="btnShowNew" runat="server" CssClass="button secondary" Text="Nouvelle installation" OnClick="btnShowNew_Click" />
                    </section>
                </div>

                <asp:Panel ID="pnlExisting" runat="server" Visible="false" CssClass="card form-panel">
                    <h2>Connexion à une base existante</h2>
                    <div class="fields">
                        <div class="field full"><label for="txtServer">Serveur SQL Server</label><asp:TextBox ID="txtServer" runat="server" MaxLength="128" required="required" oninput="existingConnectionChanged();" /></div>
                        <div class="field full"><label for="ddlAuthentication">Mode d’authentification</label><asp:DropDownList ID="ddlAuthentication" runat="server" onchange="existingConnectionChanged(); updateCredentialInputs();"><asp:ListItem Value="windows">Authentification Windows (IIS)</asp:ListItem><asp:ListItem Value="sql">Authentification SQL Server</asp:ListItem></asp:DropDownList></div>
                        <div id="existingSqlUsernameField" class="field" style="display:none"><label for="txtUsername">Nom d’utilisateur SQL</label><asp:TextBox ID="txtUsername" runat="server" MaxLength="128" autocomplete="off" oninput="existingConnectionChanged();" /></div>
                        <div id="existingSqlPasswordField" class="field" style="display:none"><label for="txtPassword">Mot de passe SQL</label><asp:TextBox ID="txtPassword" runat="server" TextMode="Password" MaxLength="128" autocomplete="new-password" oninput="existingConnectionChanged();" /></div>
                        <div class="field full"><label class="check"><asp:CheckBox ID="chkEncrypt" runat="server" Checked="true" onchange="existingConnectionChanged();" />Chiffrer la connexion (recommandé)</label></div>
                        <div class="field full"><label class="check"><asp:CheckBox ID="chkTrustCertificate" runat="server" onchange="existingConnectionChanged();" />Faire confiance au certificat du serveur</label></div>
                        <asp:Panel ID="pnlExistingDatabases" runat="server" Visible="false" CssClass="field full">
                            <label for="ddlExistingDatabases">Sélectionner une base de données</label>
                            <asp:DropDownList ID="ddlExistingDatabases" runat="server" onchange="existingDatabaseChanged();"><asp:ListItem Value="">-- sélectionner une base --</asp:ListItem></asp:DropDownList>
                        </asp:Panel>
                    </div>
                    <div class="actions">
                        <asp:Button ID="btnLoadConfiguredDatabases" runat="server" CssClass="button secondary" Text="Afficher les bases de la connexion actuelle" OnClick="btnLoadConfiguredDatabases_Click" OnClientClick="return beginSetup(this);" />
                        <asp:Button ID="btnTestExisting" runat="server" CssClass="button secondary" Text="Tester la connexion" Visible="false" OnClick="btnTestExisting_Click" OnClientClick="return beginSetup(this);" />
                        <asp:Button ID="btnSaveExisting" runat="server" CssClass="button" Text="Enregistrer la configuration" Visible="false" OnClick="btnSaveExisting_Click" OnClientClick="return beginSetup(this);" />
                    </div>
                    <p class="hint">Le mot de passe transmis est conservé temporairement côté serveur pour les étapes suivantes. Il n’est pas renvoyé dans la page et est supprimé après l’enregistrement réussi ou un changement des paramètres.</p>
                </asp:Panel>

                <asp:Panel ID="pnlNew" runat="server" Visible="false" CssClass="card form-panel">
                    <h2>Nouvelle base de données</h2>
                    <p class="hint">Le serveur et les droits sont vérifiés avant de demander le nom. Une base existante ne sera jamais modifiée.</p>
                    <div class="fields">
                        <div class="field full"><label for="txtNewServer">Serveur SQL Server</label><asp:TextBox ID="txtNewServer" runat="server" MaxLength="128" required="required" oninput="newConnectionChanged();" /></div>
                        <div class="field"><label for="ddlNewAuthentication">Mode d’authentification</label><asp:DropDownList ID="ddlNewAuthentication" runat="server" onchange="newConnectionChanged(); updateCredentialInputs();"><asp:ListItem Value="sql">Authentification SQL Server</asp:ListItem><asp:ListItem Value="windows">Authentification Windows (IIS)</asp:ListItem></asp:DropDownList></div>
                        <div id="newSqlUsernameField" class="field"><label for="txtNewUsername">Nom d’utilisateur SQL</label><asp:TextBox ID="txtNewUsername" runat="server" MaxLength="128" autocomplete="off" oninput="newConnectionChanged();" /></div>
                        <div id="newSqlPasswordField" class="field"><label for="txtNewPassword">Mot de passe SQL</label><asp:TextBox ID="txtNewPassword" runat="server" TextMode="Password" MaxLength="128" autocomplete="new-password" oninput="newConnectionChanged();" /></div>
                        <div class="field full"><label class="check"><asp:CheckBox ID="chkNewEncrypt" runat="server" Checked="true" onchange="newConnectionChanged();" />Chiffrer la connexion (recommandé)</label></div>
                        <div class="field full"><label class="check"><asp:CheckBox ID="chkNewTrustCertificate" runat="server" onchange="newConnectionChanged();" />Faire confiance au certificat du serveur</label></div>
                    </div>
                    <div class="actions">
                        <asp:Button ID="btnTestNew" runat="server" CssClass="button secondary" Text="Tester le serveur et les permissions" OnClick="btnTestNew_Click" OnClientClick="return beginSetup(this);" />
                    </div>
                    <asp:Panel ID="pnlNewDatabaseStep" runat="server" CssClass="form-panel" style="display:none">
                        <h3>Nom de la nouvelle base</h3>
                        <div class="fields">
                            <div class="field full"><label for="txtNewDatabase">Nom de la base de données</label><asp:TextBox ID="txtNewDatabase" runat="server" MaxLength="128" required="required" oninput="newDatabaseChanged();" /></div>
                        </div>
                        <div class="actions">
                            <asp:Button ID="btnCreateNew" runat="server" CssClass="button" Text="OK" style="display:none" OnClick="btnCreateNew_Click" OnClientClick="return confirmCreate(this);" />
                        </div>
                    </asp:Panel>
                    <asp:Panel ID="pnlNewConfirmationStep" runat="server" CssClass="form-panel" style="display:none">
                        <h3>Validation finale</h3>
                        <div class="fields">
                            <div class="field full"><label class="check"><asp:CheckBox ID="chkConfirmCreate" runat="server" />Je confirme la création et l’initialisation de cette base et souhaite enregistrer sa configuration.</label></div>
                        </div>
                        <div class="actions">
                            <asp:Button ID="btnSaveNew" runat="server" CssClass="button" Text="Enregistrer la configuration" style="display:none" OnClick="btnSaveNew_Click" OnClientClick="return beginSetup(this);" />
                        </div>
                    </asp:Panel>
                    <p class="hint">Les identifiants sont conservés temporairement côté serveur jusqu’à l’enregistrement. Le mot de passe n’est pas renvoyé dans la page.</p>
                </asp:Panel>
                <p class="security">Les mots de passe SQL sont chiffrés par Windows DPAPI lors de l’enregistrement dans conn.config.</p>
            </asp:Panel>
        </main>
    </form>
</body>
</html>
