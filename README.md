# QR COLLECT

Application pour collecter des textes et des photos via un lien ou un QR Code.

## Architecture

- `frontend/` : interface Vue 3 / Vite.
- `backend/` : API FastAPI et accès SQLAlchemy.
- `database/QR_COLLECT.sql` : schéma SQL Server.
- `storage/` : originaux et miniatures, conservés hors des tables SQL.

## Base SQL Server

Le fichier `database/QR_COLLECT.sql` recrée la base `QRCOLLECT` et supprime irréversiblement son contenu actuel. Ne l’exécutez pas sur une base qui contient des données à conserver.

Pour une base existante, appliquez `database/MIGRATION_RECYCLE.sql` : cette
migration ajoute les colonnes de suppression logique et leur index sans
supprimer de données. Le backend applique automatiquement la migration
additive équivalente à SQLite au démarrage.

Dans un environnement de développement, l’API démarre par défaut avec SQLite.
Pour utiliser SQL Server, définissez `DATABASE_URL` avant de lancer l’API.
Exemple de format SQLAlchemy avec Microsoft ODBC Driver 18 :

```text
mssql+pyodbc://<utilisateur>:<mot_de_passe>@<serveur>/QRCOLLECT?driver=ODBC+Driver+18+for+SQL+Server&TrustServerCertificate=yes
```

La connexion utilise l’authentification SQL Server (nom d’utilisateur et mot de
passe), pas l’identité Windows/IIS. Activez le mode mixte SQL Server et utilisez
un compte SQL autorisé sur `QRCOLLECT`. Le pilote Microsoft ODBC Driver 18 doit
être installé sur la machine qui exécute l’API. Ne mettez pas les identifiants
dans le dépôt. Initialisez la base et ses tables avec le script SQL avant de
démarrer l’API.

La page IIS de configuration se connecte à SQL Server avec ce compte SQL.
DPAPI n’est utilisé que pour protéger le mot de passe au repos dans `conn.config`;
il ne choisit pas le mode d’authentification SQL.

Avec Docker Compose, créez un fichier `.env` à la racine contenant votre URL
SQLAlchemy `DATABASE_URL`. Sans cette variable, Compose utilise une base SQLite
de développement persistée dans un volume Docker.

```powershell
$env:DATABASE_URL = "mssql+pyodbc://<utilisateur>:<mot_de_passe>@<serveur>/QRCOLLECT?driver=ODBC+Driver+18+for+SQL+Server&TrustServerCertificate=yes"
cd backend
python -m pip install -r requirements.txt
python -m uvicorn app.main:app --host 127.0.0.1 --port 8000
```

## Délai entre les inscriptions

Avec SQLite, la table `QC_DEVICE_SESSION` est créée automatiquement dans
`qrcollect.db` au démarrage de l’API. Un token aléatoire est gardé dans un cookie
HttpOnly persistant pendant 30 jours; seul son hash est enregistré en base. Après
création d’un profil, une nouvelle inscription est bloquée pendant cinq minutes.
Le bouton « Retour vers l’étape 1 » relance ce délai et le compte à rebours est
rechargé depuis l’API après actualisation. Le contrôle final est toujours fait
côté serveur. Les sessions de plus de 30 jours sont nettoyées lors du chargement
d’une session d’inscription.

## Frontend

Le thème global (`green`, `light`, `dark`, `midnight`, `black` ou `floral`) est
stocké dans `QC_APP_CONFIG`. Si la configuration n’existe pas encore, l’API
initialise le thème clair. Seul un administrateur authentifié peut le modifier
depuis `/admin`. Les deux interfaces chargent la valeur serveur avant leur
affichage et la resynchronisent toutes les cinq secondes; le thème n’est pas
stocké dans `localStorage`.
Au redémarrage de l’API, une base existante migre automatiquement la contrainte
des thèmes autorisés sans remplacer le thème déjà enregistré.

Chaque inscription peut contenir jusqu’à quatre photos, de 5 Mo maximum chacune.
Les formats acceptés restent JPG, PNG et WebP.

Dans un autre terminal :

```powershell
cd frontend
npm install
npm run dev
```

Pour servir le frontend depuis IIS, exécutez `npm run build` dans `frontend/`.
Le formulaire d’administration QR COLLECT est à `/admin`; les redirections de
connexion IIS et ASP.NET pointent maintenant vers cette route. Le `web.config`
redirige `/api` et `/storage` vers l’API locale sur le port 8000. Installez IIS
Application Request Routing (ARR), activez **Enable proxy** dans ses paramètres
serveur, et laissez l’API démarrée sur `127.0.0.1:8000`. En production, le
frontend utilise automatiquement la même origine pour l’API; en développement,
Vite relaie `/api` et `/storage` vers `http://127.0.0.1:8000`. Le frontend utilise
la même origine que la page afin que les liens ngrok ne ciblent pas le
`localhost` de chaque visiteur. `VITE_API_URL` peut remplacer cette adresse
relative uniquement si l’API dispose d’une URL accessible par les navigateurs.

### Récupération d’accès

Le participant saisit son téléphone puis valide sa demande depuis l’interface
publique. La demande génère automatiquement une ligne dans **Récupération
d’accès** avec le nom, le prénom, le téléphone et le code temporaire à 6 chiffres.
Après vérification de son identité par un moyen indépendant, l’administrateur
remet directement le code au titulaire. Le code expire après 10 minutes, est à
usage unique et autorise au maximum trois essais. Après trois échecs, la
récupération est bloquée pendant cinq minutes. Un nouveau code ne peut être
émis qu’après une minute. Le numéro de téléphone seul ne permet pas de consulter
ou modifier un compte.

Après vérification du code, le participant reçoit une session HTTP-only de
12 heures. Les tables de récupération et de session sont créées au démarrage
de l’API pour une base existante; elles figurent aussi dans
`database/QR_COLLECT.sql` pour une nouvelle installation.

Les suppressions d’inscriptions sont logiques. Les textes et les métadonnées
restent dans SQL; les photos et miniatures sont déplacées vers `backend/RECYCLE/`
(ou le volume `qrcollect_recycle` avec Docker Compose) jusqu’à restauration.

- Collecte : <http://localhost:5173>
- Administration : <http://localhost:5173/admin>
- Documentation API : <http://127.0.0.1:8000/docs>

Le mot de passe administrateur et la clé de signature doivent être configurés
avec `QRCOLLECT_ADMIN_PASSWORD` et `QRCOLLECT_TOKEN_SECRET` avant tout
déploiement. Les valeurs de développement par défaut ne sont pas adaptées à la
production.

Connaitre le port utiliser par le terminal ou powershell

```powershell
Get-NetTCPConnection -State Listen |
Select-Object LocalAddress, LocalPort, State, OwningProcess,
@{Name="Application";Expression={(Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName}} |
Format-Table -AutoSize
```

Activation de Terminal 1 - API

```powershell
cd E:\web\QRCOLLECT\backend
python -m uvicorn app.main:app --host 127.0.0.1 --port 8000
```

Activation Terminal 2 - Interface

```powershell
cd E:\web\QRCOLLECT\frontend
npm run dev
```

Pour publier les modifications du frontend sur IIS, lancez une seule de ces
commandes, selon le dossier courant :

```powershell
# Depuis la racine du dépôt
npm --prefix frontend run build

# Ou depuis le dossier frontend
cd frontend
npm run build
```

Il n'est pas nécessaire d'exécuter les deux. En développement, `npm run dev`
met les changements du frontend à jour automatiquement; aucun build n'est
nécessaire. Après un build de production, déployez le contenu de `frontend/dist`
sur IIS.
