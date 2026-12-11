# QR COLLECT

Application indépendante de GESTION FINANCIERE pour collecter des textes et des
photos via un lien ou un QR Code.

## Architecture

- `frontend/` : interface Vue 3 / Vite.
- `backend/` : API FastAPI et accès SQLAlchemy.
- `database/QR_COLLECT.sql` : schéma SQL Server.
- `storage/` : originaux et miniatures, conservés hors des tables SQL.

## Base SQL Server

Le fichier `database/QR_COLLECT.sql` recrée la base `QRCOLLECT` et supprime
irréversiblement son contenu actuel. Ne l’exécutez pas sur une base qui contient
des données à conserver.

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
