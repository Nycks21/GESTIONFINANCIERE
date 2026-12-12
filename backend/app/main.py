import errno
import filecmp
import hashlib
import hmac
import io
import logging
import math
import os
import re
import secrets
import shutil
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Literal

from fastapi import (
    Depends,
    FastAPI,
    File,
    Header,
    HTTPException,
    Query,
    Request,
    Response,
    UploadFile,
)
from fastapi.middleware.cors import CORSMiddleware
from fastapi.staticfiles import StaticFiles
from PIL import Image
from pydantic import BaseModel, Field
from sqlalchemy import inspect
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session, selectinload

from .database import Base, engine, get_db
from .models import (
    Activity,
    AccountAccessSession,
    AccountRecoveryCode,
    AppConfiguration,
    Content,
    DeviceSession,
    Photo,
    Publication,
    User,
)
from .security import (
    ADMIN_PASSWORD,
    ADMIN_TOKEN_SECRET,
    create_admin_token,
    validate_admin_token,
)

logger = logging.getLogger(__name__)

Base.metadata.create_all(bind=engine)

ALLOWED_ORIGINS = {
    origin.strip()
    for origin in os.getenv(
        "QRCOLLECT_ALLOWED_ORIGINS",
        "http://localhost:5173,http://127.0.0.1:5173",
    ).split(",")
    if origin.strip()
}
STORAGE_ROOT = Path(os.getenv("STORAGE_ROOT", "./storage")).resolve()
ORIGINALS = STORAGE_ROOT / "originals"
THUMBNAILS = STORAGE_ROOT / "thumbnails"
RECYCLE_ROOT = Path(os.getenv("RECYCLE_ROOT", "./RECYCLE")).resolve()
DEVICE_SESSION_COOKIE = "qc_device_session"
DEVICE_SESSION_TTL_SECONDS = 30 * 24 * 60 * 60
ACCOUNT_SESSION_COOKIE = "qc_account_session"
ACCOUNT_SESSION_TTL_SECONDS = 12 * 60 * 60
ACCOUNT_RECOVERY_CODE_TTL_SECONDS = 10 * 60
ACCOUNT_RECOVERY_CODE_RESEND_SECONDS = 60
ACCOUNT_RECOVERY_MAX_ATTEMPTS = 3
ACCOUNT_RECOVERY_LOCKOUT_SECONDS = 5 * 60
REGISTRATION_COOLDOWN_SECONDS = 5 * 60
ALLOWED_THEMES = ("green", "light", "dark", "midnight", "black", "floral")
MAX_PHOTOS_PER_CONTENT = 4


def ensure_recycle_schema():
    with engine.begin() as connection:
        columns = {
            column["name"].upper()
            for column in inspect(connection).get_columns(User.__tablename__)
        }
        missing = {"IS_DELETED", "DELETED_AT"} - columns

        if missing and engine.dialect.name == "sqlite":
            if "IS_DELETED" in missing:
                connection.exec_driver_sql(
                    "ALTER TABLE UTILISATEURS "
                    "ADD COLUMN IS_DELETED BOOLEAN NOT NULL DEFAULT 0"
                )
                missing.remove("IS_DELETED")
            if "DELETED_AT" in missing:
                connection.exec_driver_sql(
                    "ALTER TABLE UTILISATEURS ADD COLUMN DELETED_AT DATETIME NULL"
                )
                missing.remove("DELETED_AT")

        if missing:
            missing_columns = ", ".join(sorted(missing))
            raise RuntimeError(
                "La base doit être mise à jour avant le démarrage de QR COLLECT. "
                f"Exécutez database/MIGRATION_RECYCLE.sql; colonnes manquantes : {missing_columns}."
            )


def ensure_theme_schema(database_engine=engine):
    with database_engine.begin() as connection:
        inspector = inspect(connection)
        if not inspector.has_table(AppConfiguration.__tablename__):
            return

        if database_engine.dialect.name == "sqlite":
            result = connection.exec_driver_sql(
                "SELECT sql FROM sqlite_master "
                "WHERE type = 'table' AND name = 'QC_APP_CONFIG'"
            ).scalar_one_or_none() or ""
            if all(f"'{theme}'" in result for theme in ALLOWED_THEMES):
                return

            old_table = "QC_APP_CONFIG_OLD"
            if inspector.has_table(old_table):
                raise RuntimeError(
                    f"La migration de {AppConfiguration.__tablename__} "
                    f"est déjà en cours; la table {old_table} existe."
                )
            connection.exec_driver_sql(
                "ALTER TABLE QC_APP_CONFIG RENAME TO QC_APP_CONFIG_OLD"
            )
            AppConfiguration.__table__.create(connection)
            connection.exec_driver_sql(
                "INSERT INTO QC_APP_CONFIG (ID, THEME, DATE_MODIFICATION) "
                "SELECT ID, THEME, DATE_MODIFICATION FROM QC_APP_CONFIG_OLD"
            )
            connection.exec_driver_sql("DROP TABLE QC_APP_CONFIG_OLD")
            return

        if database_engine.dialect.name == "mssql":
            constraints = inspector.get_check_constraints(
                AppConfiguration.__tablename__
            )
            theme_constraint = next(
                (
                    constraint
                    for constraint in constraints
                    if constraint["name"] == "CK_QC_APP_CONFIG_THEME"
                ),
                None,
            )
            if theme_constraint and all(
                f"'{theme}'" in (theme_constraint.get("sqltext") or "")
                for theme in ALLOWED_THEMES
            ):
                return
            if theme_constraint:
                connection.exec_driver_sql(
                    "ALTER TABLE dbo.QC_APP_CONFIG "
                    "DROP CONSTRAINT CK_QC_APP_CONFIG_THEME"
                )
            values = ", ".join(f"'{theme}'" for theme in ALLOWED_THEMES)
            connection.exec_driver_sql(
                "ALTER TABLE dbo.QC_APP_CONFIG "
                "ADD CONSTRAINT CK_QC_APP_CONFIG_THEME "
                f"CHECK (THEME IN ({values}))"
            )


def ensure_photo_order_schema(database_engine=engine):
    if database_engine.dialect.name != "mssql":
        return

    with database_engine.begin() as connection:
        inspector = inspect(connection)
        if not inspector.has_table(Photo.__tablename__):
            return
        constraints = inspector.get_check_constraints(Photo.__tablename__)
        order_constraint = next(
            (
                constraint
                for constraint in constraints
                if constraint["name"] == "CK_PHOTOS_ORDRE"
            ),
            None,
        )
        if order_constraint:
            check_sql = re.sub(
                r"[\s\[\]\(\)]",
                "",
                (order_constraint.get("sqltext") or "").upper(),
            )
            if (
                "BETWEEN1AND4" in check_sql
                or ("ORDRE>=1" in check_sql and "ORDRE<=4" in check_sql)
            ):
                return
        if order_constraint:
            connection.exec_driver_sql(
                "ALTER TABLE dbo.PHOTOS DROP CONSTRAINT CK_PHOTOS_ORDRE"
            )
        connection.exec_driver_sql(
            "ALTER TABLE dbo.PHOTOS "
            "ADD CONSTRAINT CK_PHOTOS_ORDRE CHECK (ORDRE BETWEEN 1 AND 4)"
        )


def ensure_account_recovery_schema(database_engine=engine):
    with database_engine.begin() as connection:
        inspector = inspect(connection)
        table_name = AccountRecoveryCode.__tablename__
        if not inspector.has_table(table_name):
            return
        columns = {
            column["name"].upper()
            for column in inspector.get_columns(table_name)
        }
        migrations = {
            "CODE_DISPLAY": (
                "VARCHAR(6)" if database_engine.dialect.name == "sqlite" else "CHAR(6)"
            ),
            "LOCKOUT_UNTIL": "DATETIME",
        }
        for column, column_type in migrations.items():
            if column in columns:
                continue
            if database_engine.dialect.name == "sqlite":
                connection.exec_driver_sql(
                    f"ALTER TABLE {table_name} ADD COLUMN {column} {column_type} NULL"
                )
            elif database_engine.dialect.name == "mssql":
                connection.exec_driver_sql(
                    f"ALTER TABLE dbo.{table_name} ADD {column} {column_type} NULL"
                )


ensure_recycle_schema()
ensure_theme_schema()
ensure_photo_order_schema()
ensure_account_recovery_schema()
ORIGINALS.mkdir(parents=True, exist_ok=True)
THUMBNAILS.mkdir(parents=True, exist_ok=True)
RECYCLE_ROOT.mkdir(parents=True, exist_ok=True)

app = FastAPI(title="QR COLLECT API", version="1.0.0")
app.add_middleware(
    CORSMiddleware,
    allow_origins=sorted(ALLOWED_ORIGINS),
    allow_credentials=True,
    allow_methods=["*"],
    allow_headers=["*"],
)
app.mount("/storage", StaticFiles(directory=str(STORAGE_ROOT)), name="storage")


class ProfileInput(BaseModel):
    nom: str = Field(min_length=1, max_length=100)
    prenoms: str = Field(min_length=1, max_length=150)
    telephone: str = Field(min_length=6, max_length=20)


class TextInput(BaseModel):
    texte: str = Field(max_length=5000)
    row_version: int | None = None


class PublicationInput(BaseModel):
    active: bool
    message: str | None = None


class ThemeInput(BaseModel):
    theme: Literal["green", "light", "dark", "midnight", "black", "floral"]


class AdminLogin(BaseModel):
    password: str


class RecoveryPhoneInput(BaseModel):
    telephone: str = Field(min_length=6, max_length=20)


class RecoveryCodeInput(RecoveryPhoneInput):
    code: str = Field(min_length=1, max_length=32)


def normalize_phone(value: str) -> str:
    phone = "".join(character for character in value if character.isdigit())
    if not 6 <= len(phone) <= 20:
        raise HTTPException(status_code=422, detail="Numéro de téléphone invalide.")
    return phone


def utc_now() -> datetime:
    return datetime.now(timezone.utc).replace(tzinfo=None)


def hash_device_token(token: str) -> str:
    return hashlib.sha512(token.encode("utf-8")).hexdigest()


def hash_account_token(token: str) -> str:
    return hashlib.sha512(token.encode("utf-8")).hexdigest()


def create_account_session(db: Session, user: User, now: datetime) -> str:
    db.query(AccountAccessSession).filter(
        AccountAccessSession.DATE_EXPIRATION <= now,
    ).delete(synchronize_session=False)
    db.query(AccountAccessSession).filter(
        AccountAccessSession.ID_USER == user.ID,
        AccountAccessSession.ACTIVE.is_(True),
    ).update(
        {AccountAccessSession.ACTIVE: False},
        synchronize_session=False,
    )
    token = secrets.token_urlsafe(32)
    db.add(
        AccountAccessSession(
            ID_USER=user.ID,
            TOKEN_HASH=hash_account_token(token),
            DATE_CREATION=now,
            DATE_EXPIRATION=now + timedelta(seconds=ACCOUNT_SESSION_TTL_SECONDS),
            ACTIVE=True,
        )
    )
    return token


def set_account_session_cookie(response: Response, request: Request, token: str):
    forwarded_proto = request.headers.get("x-forwarded-proto", "").split(",", 1)[0].strip().lower()
    response.set_cookie(
        key=ACCOUNT_SESSION_COOKIE,
        value=token,
        max_age=ACCOUNT_SESSION_TTL_SECONDS,
        httponly=True,
        secure=request.url.scheme == "https" or forwarded_proto == "https",
        samesite="lax",
        path="/",
    )


def require_account_user(
    request: Request,
    db: Session = Depends(get_db),
) -> User:
    token = request.cookies.get(ACCOUNT_SESSION_COOKIE)
    if token:
        account_session = (
            db.query(AccountAccessSession)
            .filter(
                AccountAccessSession.TOKEN_HASH == hash_account_token(token),
                AccountAccessSession.ACTIVE.is_(True),
                AccountAccessSession.DATE_EXPIRATION > utc_now(),
            )
            .first()
        )
        if account_session:
            user = db.query(User).filter(
                User.ID == account_session.ID_USER,
                User.IS_DELETED.is_(False),
            ).first()
            if user:
                return user
    raise HTTPException(
        status_code=401,
        detail="Session expirée ou accès non autorisé. Demandez un nouveau code à l’administration.",
    )


def recovery_code_hash(user_id: int, salt: str, code: str) -> str:
    message = f"{user_id}:{salt}:{code}".encode("utf-8")
    return hmac.new(
        ADMIN_TOKEN_SECRET.encode("utf-8"),
        message,
        hashlib.sha256,
    ).hexdigest()


def begin_device_session_transaction(db: Session):
    if db.get_bind().dialect.name == "sqlite":
        db.connection().exec_driver_sql("BEGIN IMMEDIATE")


def remaining_registration_seconds(device_session: DeviceSession, now: datetime) -> int:
    next_allowed = device_session.DATE_PROCHAINE_INSCRIPTION
    if not next_allowed:
        return 0
    return max(0, math.ceil((next_allowed - now).total_seconds()))


def require_device_session(db: Session, request: Request) -> DeviceSession:
    token = request.cookies.get(DEVICE_SESSION_COOKIE)
    if not token:
        raise HTTPException(
            status_code=401,
            detail={
                "code": "device_session_required",
                "message": "Rechargez la page pour démarrer une session d’inscription.",
            },
        )

    device_session = (
        db.query(DeviceSession)
        .filter(
            DeviceSession.TOKEN_HASH == hash_device_token(token),
            DeviceSession.ACTIVE.is_(True),
            DeviceSession.DATE_CREATION >= utc_now() - timedelta(seconds=DEVICE_SESSION_TTL_SECONDS),
        )
        .first()
    )
    if not device_session:
        raise HTTPException(
            status_code=401,
            detail={
                "code": "invalid_device_session",
                "message": "La session d’inscription a expiré. Actualisez la page.",
            },
        )
    return device_session


def set_device_session_cookie(response: Response, request: Request, token: str):
    forwarded_proto = request.headers.get("x-forwarded-proto", "").split(",", 1)[0].strip().lower()
    response.set_cookie(
        key=DEVICE_SESSION_COOKIE,
        value=token,
        max_age=DEVICE_SESSION_TTL_SECONDS,
        httponly=True,
        secure=request.url.scheme == "https" or forwarded_proto == "https",
        samesite="lax",
        path="/",
    )


def _is_within(path: Path, root: Path) -> bool:
    try:
        path.resolve().relative_to(root.resolve())
        return True
    except ValueError:
        return False


def _thumbnail_path(original: Path) -> Path:
    return THUMBNAILS / f"{original.stem}_thumb{original.suffix}"


def _plan_recycle_file_moves(user_id: int, photos: list[Photo], restoring: bool):
    recycle_user = RECYCLE_ROOT / str(user_id)
    if not restoring and recycle_user.exists():
        raise HTTPException(
            status_code=409,
            detail="Un dossier de corbeille existe déjà pour cette inscription.",
        )

    source_root = recycle_user / "originals" if restoring else ORIGINALS
    destination_root = ORIGINALS if restoring else recycle_user / "originals"
    thumbnail_source_root = recycle_user / "thumbnails" if restoring else THUMBNAILS
    thumbnail_destination_root = THUMBNAILS if restoring else recycle_user / "thumbnails"
    moves = []
    photo_paths = {}
    destinations = set()

    for photo in photos:
        original = Path(photo.CHEMIN_FICHIER).resolve()
        if not _is_within(original, source_root):
            raise HTTPException(
                status_code=409,
                detail="Le chemin d’une photo ne correspond pas à son emplacement attendu.",
            )
        if not original.is_file():
            raise HTTPException(
                status_code=409,
                detail="Une photo est introuvable; l’inscription n’a pas été modifiée.",
            )

        destination = destination_root / original.name
        if destination.exists() or str(destination).casefold() in destinations:
            raise HTTPException(
                status_code=409,
                detail="Un fichier portant déjà le nom d’une photo existe à destination.",
            )
        destinations.add(str(destination).casefold())
        moves.append((original, destination))
        photo_paths[photo.ID_PHOTO] = str(destination)

        thumbnail_name = f"{original.stem}_thumb{original.suffix}"
        thumbnail = thumbnail_source_root / thumbnail_name
        if thumbnail.exists():
            if not thumbnail.is_file():
                raise HTTPException(
                    status_code=409,
                    detail="Une miniature n’est pas un fichier valide.",
                )
            thumbnail_destination = thumbnail_destination_root / thumbnail_name
            if (
                thumbnail_destination.exists()
                or str(thumbnail_destination).casefold() in destinations
            ):
                raise HTTPException(
                    status_code=409,
                    detail="Une miniature portant déjà ce nom existe à destination.",
                )
            destinations.add(str(thumbnail_destination).casefold())
            moves.append((thumbnail, thumbnail_destination))

    return moves, photo_paths, recycle_user


def _move_file(source: Path, destination: Path):
    if not source.is_file():
        raise FileNotFoundError(f"Fichier source introuvable : {source.name}")
    if destination.exists():
        raise FileExistsError(f"Le fichier destination existe déjà : {destination.name}")

    destination.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.rename(source, destination)
        return
    except OSError as error:
        if error.errno != errno.EXDEV:
            raise

    temporary = destination.with_name(
        f".{destination.name}.{secrets.token_hex(8)}.tmp"
    )
    try:
        shutil.copy2(source, temporary)
        if not filecmp.cmp(source, temporary, shallow=False):
            raise OSError("La copie du fichier ne correspond pas à l’original.")
        os.rename(temporary, destination)
        source.unlink()
    except Exception as error:
        cleanup_errors = []
        for path in (temporary, destination):
            try:
                path.unlink(missing_ok=True)
            except OSError as cleanup_error:
                cleanup_errors.append(cleanup_error)
        if cleanup_errors:
            logger.error(
                "Échec du nettoyage d’une copie temporaire après une erreur de déplacement.",
                exc_info=cleanup_errors[0],
            )
        raise


def _rollback_file_moves(moved: list[tuple[Path, Path]]):
    failures = []
    for source, destination in reversed(moved):
        try:
            if source.exists():
                raise FileExistsError(f"Le chemin de restauration existe déjà : {source.name}")
            if not destination.is_file():
                raise FileNotFoundError(f"Fichier déplacé introuvable : {destination.name}")
            _move_file(destination, source)
        except OSError as error:
            failures.append(error)
    return failures


def _remove_empty_recycle_directory(path: Path):
    for directory in (path / "originals", path / "thumbnails", path):
        try:
            directory.rmdir()
        except FileNotFoundError:
            continue
        except OSError:
            return


def get_publication(db: Session) -> Publication:
    publication = db.query(Publication).first()
    if not publication:
        publication = Publication(ID=1, PUBLICATION_ACTIVE=True)
        db.add(publication)
        db.commit()
        db.refresh(publication)
    return publication


def get_global_configuration(db: Session) -> AppConfiguration:
    config = db.query(AppConfiguration).filter(AppConfiguration.ID == 1).first()
    if config:
        return config

    config = AppConfiguration(ID=1, THEME="light", DATE_MODIFICATION=utc_now())
    db.add(config)
    try:
        db.commit()
    except IntegrityError:
        db.rollback()
        config = db.query(AppConfiguration).filter(AppConfiguration.ID == 1).first()
        if not config:
            raise
        return config
    db.refresh(config)
    return config


def require_publication(db: Session):
    publication = get_publication(db)
    if not publication.PUBLICATION_ACTIVE:
        raise HTTPException(status_code=403, detail=publication.MESSAGE_FERMETURE or "Les inscriptions sont temporairement fermées.")


def get_admin(authorization: str | None = Header(default=None)):
    token = authorization[7:] if authorization and authorization.startswith("Bearer ") else None
    if not validate_admin_token(token):
        raise HTTPException(status_code=401, detail="Authentification administrateur requise.")


def log_activity(db: Session, action: str, details: str | None = None):
    db.add(Activity(ACTION=action, DETAILS=details))
    db.commit()


def generate_code(db: Session) -> str:
    while True:
        code = str(secrets.randbelow(900000000000) + 100000000000)
        if not db.query(User).filter(User.CODE_USER == code).first():
            return code


def profile_payload(db: Session, user: User):
    content = db.query(Content).filter(Content.ID_USER == user.ID).first()
    if not content:
        content = Content(ID_USER=user.ID, TEXTE="", STATUT="BROUILLON")
        db.add(content)
        try:
            db.flush()
            db.commit()
            db.refresh(content)
        except Exception as error:
            db.rollback()
            raise HTTPException(
                status_code=500,
                detail="Impossible de charger le contenu de l’inscription.",
            ) from error
    if content.ROW_VERSION is None:
        content.ROW_VERSION = 1
    photos = [
        {"name": photo.NOM_FICHIER, "order": photo.ORDRE,
         "status": photo.STATUT, "url": f"/storage/originals/{Path(photo.CHEMIN_FICHIER).name}",
         "thumbnail": f"/storage/thumbnails/{Path(photo.CHEMIN_FICHIER).stem}_thumb{Path(photo.CHEMIN_FICHIER).suffix}"}
        for photo in sorted(content.photos, key=lambda item: item.ORDRE)
    ]
    return {
        "code": user.CODE_USER,
        "nom": user.NOM,
        "prenoms": user.PRENOMS,
        "telephone": user.TELEPHONE,
        "dateCreation": user.DATE_CREATION.isoformat() if user.DATE_CREATION else None,
        "dateModification": user.DATE_MODIFICATION.isoformat() if user.DATE_MODIFICATION else None,
        "content": {
            "texte": content.TEXTE or "",
            "statut": content.STATUT,
            "rowVersion": content.ROW_VERSION,
            "photos": photos,
        },
    }


@app.get("/api/publication/status")
def publication_status(db: Session = Depends(get_db)):
    publication = get_publication(db)
    return {
        "active": publication.PUBLICATION_ACTIVE,
        "message": publication.MESSAGE_FERMETURE,
        "datePublication": publication.DATE_PUBLICATION.isoformat() if publication.DATE_PUBLICATION else None,
        "dateArret": publication.DATE_ARRET.isoformat() if publication.DATE_ARRET else None,
    }


@app.get("/api/theme")
def get_global_theme(db: Session = Depends(get_db)):
    config = get_global_configuration(db)
    return {"theme": config.THEME}


@app.put("/api/admin/theme", dependencies=[Depends(get_admin)])
def update_global_theme(payload: ThemeInput, db: Session = Depends(get_db)):
    config = get_global_configuration(db)
    config.THEME = payload.theme
    config.DATE_MODIFICATION = utc_now()
    db.commit()
    return {"theme": config.THEME}


@app.get("/api/registration/session")
def registration_session(
    request: Request,
    response: Response,
    db: Session = Depends(get_db),
):
    begin_device_session_transaction(db)
    now = utc_now()
    session_cutoff = now - timedelta(seconds=DEVICE_SESSION_TTL_SECONDS)
    db.query(DeviceSession).filter(
        DeviceSession.DATE_CREATION < session_cutoff,
    ).delete(synchronize_session=False)

    token = request.cookies.get(DEVICE_SESSION_COOKIE)
    device_session = None
    if token:
        device_session = (
            db.query(DeviceSession)
            .filter(
                DeviceSession.TOKEN_HASH == hash_device_token(token),
                DeviceSession.ACTIVE.is_(True),
                DeviceSession.DATE_CREATION >= session_cutoff,
            )
            .first()
        )

    if device_session:
        db.commit()
        remaining_seconds = remaining_registration_seconds(device_session, now)
    else:
        token = secrets.token_urlsafe(32)
        device_session = DeviceSession(
            TOKEN_HASH=hash_device_token(token),
            DATE_CREATION=now,
            ACTIVE=True,
        )
        db.add(device_session)
        db.commit()
        set_device_session_cookie(response, request, token)
        remaining_seconds = 0

    return {
        "remainingSeconds": remaining_seconds,
        "serverNow": now.isoformat(),
    }


@app.post("/api/registration/cooldown")
def start_registration_cooldown(
    request: Request,
    response: Response,
    db: Session = Depends(get_db),
):
    begin_device_session_transaction(db)
    device_session = require_device_session(db, request)
    now = utc_now()
    device_session.DATE_PROCHAINE_INSCRIPTION = now + timedelta(
        seconds=REGISTRATION_COOLDOWN_SECONDS
    )
    account_token = request.cookies.get(ACCOUNT_SESSION_COOKIE)
    if account_token:
        account_session = db.query(AccountAccessSession).filter(
            AccountAccessSession.TOKEN_HASH == hash_account_token(account_token),
            AccountAccessSession.ACTIVE.is_(True),
        ).first()
        if account_session:
            account_session.ACTIVE = False
    db.commit()
    forwarded_proto = request.headers.get("x-forwarded-proto", "").split(",", 1)[0].strip().lower()
    response.delete_cookie(
        ACCOUNT_SESSION_COOKIE,
        path="/",
        httponly=True,
        secure=request.url.scheme == "https" or forwarded_proto == "https",
        samesite="lax",
    )
    return {
        "remainingSeconds": REGISTRATION_COOLDOWN_SECONDS,
        "serverNow": now.isoformat(),
    }


@app.post("/api/users/register")
def register(
    profile: ProfileInput,
    request: Request,
    response: Response,
    db: Session = Depends(get_db),
):
    require_publication(db)
    begin_device_session_transaction(db)
    device_session = require_device_session(db, request)
    now = utc_now()
    remaining_seconds = remaining_registration_seconds(device_session, now)
    if remaining_seconds:
        db.rollback()
        raise HTTPException(
            status_code=429,
            detail={
                "code": "registration_cooldown",
                "message": "Une nouvelle inscription n’est pas encore disponible.",
                "remaining_seconds": remaining_seconds,
            },
            headers={"Retry-After": str(remaining_seconds)},
        )

    phone = normalize_phone(profile.telephone)
    if db.query(User).filter(User.TELEPHONE == phone).first():
        db.rollback()
        raise HTTPException(
            status_code=409,
            detail="Ce numéro de téléphone existe déjà. Un numéro ne peut être utilisé qu’une seule fois.",
        )

    user = User(
        CODE_USER=generate_code(db),
        NOM=profile.nom.strip(),
        PRENOMS=profile.prenoms.strip(),
        TELEPHONE=phone,
    )
    db.add(user)
    try:
        db.flush()
        db.add(Content(ID_USER=user.ID, TEXTE="", STATUT="BROUILLON"))
        account_token = create_account_session(db, user, now)
        device_session.DATE_DERNIERE_INSCRIPTION = now
        device_session.DATE_PROCHAINE_INSCRIPTION = now + timedelta(
            seconds=REGISTRATION_COOLDOWN_SECONDS
        )
        db.add(Activity(ACTION="CREATION_INSCRIPTION", DETAILS=f"CODE={user.CODE_USER}"))
        db.commit()
        set_account_session_cookie(response, request, account_token)
    except IntegrityError as error:
        db.rollback()
        if db.query(User).filter(User.TELEPHONE == phone).first():
            raise HTTPException(
                status_code=409,
                detail="Ce numéro de téléphone existe déjà. Un numéro ne peut être utilisé qu’une seule fois.",
            ) from error
        raise
    db.refresh(user)
    result = profile_payload(db, user)
    result["cooldownSeconds"] = REGISTRATION_COOLDOWN_SECONDS
    return result


@app.get("/api/account/session")
def account_session_profile(
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    return profile_payload(db, user)


@app.put("/api/users/me")
def update_profile(
    profile: ProfileInput,
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    require_publication(db)
    phone = normalize_phone(profile.telephone)
    other = db.query(User).filter(
        User.ID != user.ID,
        User.TELEPHONE == phone,
    ).first()
    if other:
        raise HTTPException(status_code=409, detail="Ce numéro est déjà utilisé.")
    user.NOM = profile.nom.strip()
    user.PRENOMS = profile.prenoms.strip()
    user.TELEPHONE = phone
    user.DATE_MODIFICATION = datetime.now()
    user.ROW_VERSION += 1
    db.commit()
    db.refresh(user)
    log_activity(db, "MODIFICATION_PROFIL", f"CODE={user.CODE_USER}")
    return profile_payload(db, user)


@app.post("/api/admin/account-recovery-codes", dependencies=[Depends(get_admin)])
def issue_account_recovery_code(
    payload: RecoveryPhoneInput,
    db: Session = Depends(get_db),
):
    begin_device_session_transaction(db)
    phone = normalize_phone(payload.telephone)
    user = db.query(User).filter(
        User.TELEPHONE == phone,
        User.IS_DELETED.is_(False),
    ).first()
    if not user:
        raise HTTPException(status_code=404, detail="Aucune inscription active pour ce numéro.")

    now = utc_now()
    recovery = (
        db.query(AccountRecoveryCode)
        .filter(AccountRecoveryCode.ID_USER == user.ID)
        .with_for_update()
        .first()
    )
    if recovery and recovery.LOCKOUT_UNTIL and recovery.LOCKOUT_UNTIL > now:
        retry_after = max(
            1,
            math.ceil((recovery.LOCKOUT_UNTIL - now).total_seconds()),
        )
        raise HTTPException(
            status_code=429,
            detail={
                "code": "account_recovery_locked",
                "message": "Trop de tentatives. Réessayez dans cinq minutes.",
                "retry_after_seconds": retry_after,
            },
            headers={"Retry-After": str(retry_after)},
        )
    if recovery and recovery.DATE_ISSUED > now - timedelta(
        seconds=ACCOUNT_RECOVERY_CODE_RESEND_SECONDS
    ):
        retry_after = max(
            1,
            math.ceil(
                ACCOUNT_RECOVERY_CODE_RESEND_SECONDS
                - (now - recovery.DATE_ISSUED).total_seconds()
            ),
        )
        raise HTTPException(
            status_code=429,
            detail=f"Attendez {retry_after} seconde(s) avant de générer un autre code.",
            headers={"Retry-After": str(retry_after)},
        )

    code = f"{secrets.randbelow(900000) + 100000}"
    salt = secrets.token_hex(16)
    if recovery:
        recovery.CODE_HASH = recovery_code_hash(user.ID, salt, code)
        recovery.CODE_SALT = salt
        recovery.CODE_DISPLAY = code
        recovery.DATE_ISSUED = now
        recovery.DATE_EXPIRATION = now + timedelta(
            seconds=ACCOUNT_RECOVERY_CODE_TTL_SECONDS
        )
        recovery.ATTEMPTS = 0
        recovery.USED_AT = None
        recovery.LOCKOUT_UNTIL = None
    else:
        recovery = AccountRecoveryCode(
            ID_USER=user.ID,
            CODE_HASH=recovery_code_hash(user.ID, salt, code),
            CODE_SALT=salt,
            CODE_DISPLAY=code,
            DATE_ISSUED=now,
            DATE_EXPIRATION=now + timedelta(
                seconds=ACCOUNT_RECOVERY_CODE_TTL_SECONDS
            ),
            ATTEMPTS=0,
            LOCKOUT_UNTIL=None,
        )
        db.add(recovery)
    db.add(Activity(ACTION="GENERATION_CODE_RECUPERATION", DETAILS=f"CODE={user.CODE_USER}"))
    db.commit()
    return {
        "recoveryCode": code,
        "nom": user.NOM,
        "prenoms": user.PRENOMS,
        "telephone": user.TELEPHONE,
        "expiresInSeconds": ACCOUNT_RECOVERY_CODE_TTL_SECONDS,
    }


@app.get("/api/admin/account-recovery-codes", dependencies=[Depends(get_admin)])
def list_account_recovery_codes(db: Session = Depends(get_db)):
    now = utc_now()
    db.query(AccountRecoveryCode).filter(
        AccountRecoveryCode.DATE_EXPIRATION <= now,
    ).update(
        {AccountRecoveryCode.CODE_DISPLAY: None},
        synchronize_session=False,
    )
    db.commit()

    recoveries = (
        db.query(AccountRecoveryCode, User)
        .join(User, User.ID == AccountRecoveryCode.ID_USER)
        .filter(
            User.IS_DELETED.is_(False),
            AccountRecoveryCode.USED_AT.is_(None),
            AccountRecoveryCode.DATE_EXPIRATION > now,
            AccountRecoveryCode.CODE_DISPLAY.is_not(None),
        )
        .order_by(AccountRecoveryCode.DATE_ISSUED.desc())
        .all()
    )
    return [
        {
            "nom": user.NOM,
            "prenoms": user.PRENOMS,
            "telephone": user.TELEPHONE,
            "code": recovery.CODE_DISPLAY,
            "expiresAt": recovery.DATE_EXPIRATION.replace(
                tzinfo=timezone.utc
            ).isoformat(),
            "issuedAt": recovery.DATE_ISSUED.replace(
                tzinfo=timezone.utc
            ).isoformat(),
        }
        for recovery, user in recoveries
    ]


@app.post("/api/account-recovery/request")
def request_account_recovery(
    payload: RecoveryPhoneInput,
    db: Session = Depends(get_db),
):
    begin_device_session_transaction(db)
    phone = normalize_phone(payload.telephone)
    user = db.query(User).filter(
        User.TELEPHONE == phone,
        User.IS_DELETED.is_(False),
    ).first()

    now = utc_now()
    if user:
        recovery = (
            db.query(AccountRecoveryCode)
            .filter(AccountRecoveryCode.ID_USER == user.ID)
            .with_for_update()
            .first()
        )
        if recovery and recovery.LOCKOUT_UNTIL and recovery.LOCKOUT_UNTIL > now:
            retry_after = max(
                1,
                math.ceil((recovery.LOCKOUT_UNTIL - now).total_seconds()),
            )
            raise HTTPException(
                status_code=429,
                detail={
                    "code": "account_recovery_locked",
                    "message": "Trop de tentatives. Réessayez dans cinq minutes.",
                    "retry_after_seconds": retry_after,
                },
                headers={"Retry-After": str(retry_after)},
            )
        if recovery and recovery.DATE_ISSUED > now - timedelta(
            seconds=ACCOUNT_RECOVERY_CODE_RESEND_SECONDS
        ):
            db.commit()
            return {
                "requested": True,
                "retryAfterSeconds": max(
                    1,
                    math.ceil(
                        ACCOUNT_RECOVERY_CODE_RESEND_SECONDS
                        - (now - recovery.DATE_ISSUED).total_seconds()
                    ),
                ),
            }

        code = f"{secrets.randbelow(900000) + 100000}"
        salt = secrets.token_hex(16)
        if recovery:
            recovery.CODE_HASH = recovery_code_hash(user.ID, salt, code)
            recovery.CODE_SALT = salt
            recovery.CODE_DISPLAY = code
            recovery.DATE_ISSUED = now
            recovery.DATE_EXPIRATION = now + timedelta(
                seconds=ACCOUNT_RECOVERY_CODE_TTL_SECONDS
            )
            recovery.ATTEMPTS = 0
            recovery.USED_AT = None
            recovery.LOCKOUT_UNTIL = None
        else:
            recovery = AccountRecoveryCode(
                ID_USER=user.ID,
                CODE_HASH=recovery_code_hash(user.ID, salt, code),
                CODE_SALT=salt,
                CODE_DISPLAY=code,
                DATE_ISSUED=now,
                DATE_EXPIRATION=now + timedelta(
                    seconds=ACCOUNT_RECOVERY_CODE_TTL_SECONDS
                ),
                ATTEMPTS=0,
                LOCKOUT_UNTIL=None,
            )
            db.add(recovery)
        db.add(Activity(ACTION="DEMANDE_RECUPERATION_COMPTE", DETAILS=f"CODE={user.CODE_USER}"))
        db.commit()

    return {
        "requested": True,
        "retryAfterSeconds": ACCOUNT_RECOVERY_CODE_RESEND_SECONDS,
    }


@app.post("/api/account-recovery/verify")
def verify_account_recovery(
    payload: RecoveryCodeInput,
    request: Request,
    response: Response,
    db: Session = Depends(get_db),
):
    begin_device_session_transaction(db)
    phone = normalize_phone(payload.telephone)
    code = re.sub(r"[\s-]", "", payload.code)
    user = db.query(User).filter(
        User.TELEPHONE == phone,
        User.IS_DELETED.is_(False),
    ).first()
    recovery = None
    if user:
        recovery = (
            db.query(AccountRecoveryCode)
            .filter(AccountRecoveryCode.ID_USER == user.ID)
            .with_for_update()
            .first()
        )
    now = utc_now()
    generic_error = HTTPException(
        status_code=401,
        detail={
            "code": "invalid_recovery_code",
            "message": "Code invalide ou expiré. Demandez un nouveau code à l’administration.",
        },
    )
    if user and recovery and recovery.LOCKOUT_UNTIL:
        if recovery.LOCKOUT_UNTIL > now:
            retry_after = max(
                1,
                math.ceil((recovery.LOCKOUT_UNTIL - now).total_seconds()),
            )
            db.rollback()
            raise HTTPException(
                status_code=429,
                detail={
                    "code": "account_recovery_locked",
                    "message": "Trop de tentatives. Réessayez dans cinq minutes.",
                    "retry_after_seconds": retry_after,
                },
                headers={"Retry-After": str(retry_after)},
            )
        recovery.LOCKOUT_UNTIL = None
        recovery.ATTEMPTS = 0
        db.flush()
    if (
        not user
        or not recovery
        or recovery.USED_AT is not None
        or recovery.DATE_EXPIRATION <= now
        or recovery.ATTEMPTS >= ACCOUNT_RECOVERY_MAX_ATTEMPTS
    ):
        db.rollback()
        raise generic_error

    stored_hash = recovery.CODE_HASH
    valid_format = re.fullmatch(r"[0-9]{6}", code) is not None
    valid_code = valid_format and hmac.compare_digest(
        stored_hash,
        recovery_code_hash(user.ID, recovery.CODE_SALT, code),
    )
    claim = db.query(AccountRecoveryCode).filter(
        AccountRecoveryCode.ID == recovery.ID,
        AccountRecoveryCode.CODE_HASH == stored_hash,
        AccountRecoveryCode.USED_AT.is_(None),
        AccountRecoveryCode.DATE_EXPIRATION > now,
        AccountRecoveryCode.ATTEMPTS < ACCOUNT_RECOVERY_MAX_ATTEMPTS,
    )
    updates = {
        AccountRecoveryCode.ATTEMPTS: AccountRecoveryCode.ATTEMPTS + 1,
    }
    attempt_number = recovery.ATTEMPTS + 1
    if valid_code:
        updates[AccountRecoveryCode.USED_AT] = now
        updates[AccountRecoveryCode.CODE_DISPLAY] = None
    elif attempt_number >= ACCOUNT_RECOVERY_MAX_ATTEMPTS:
        updates[AccountRecoveryCode.LOCKOUT_UNTIL] = now + timedelta(
            seconds=ACCOUNT_RECOVERY_LOCKOUT_SECONDS
        )
        updates[AccountRecoveryCode.CODE_DISPLAY] = None
    if claim.update(updates, synchronize_session=False) != 1:
        db.rollback()
        raise generic_error

    if not valid_code:
        db.commit()
        if attempt_number >= ACCOUNT_RECOVERY_MAX_ATTEMPTS:
            raise HTTPException(
                status_code=429,
                detail={
                    "code": "account_recovery_locked",
                    "message": "Code incorrect. Trois tentatives échouées : accès bloqué pendant cinq minutes.",
                    "retry_after_seconds": ACCOUNT_RECOVERY_LOCKOUT_SECONDS,
                },
                headers={"Retry-After": str(ACCOUNT_RECOVERY_LOCKOUT_SECONDS)},
            )
        attempts_remaining = ACCOUNT_RECOVERY_MAX_ATTEMPTS - attempt_number
        raise HTTPException(
            status_code=401,
            detail={
                "code": "invalid_recovery_code",
                "message": f"Code de récupération incorrect. Il vous reste {attempts_remaining} tentative(s).",
                "attempts_remaining": attempts_remaining,
            },
        )

    account_token = create_account_session(db, user, now)
    db.add(Activity(ACTION="RECUPERATION_COMPTE", DETAILS=f"CODE={user.CODE_USER}"))
    db.commit()
    set_account_session_cookie(response, request, account_token)
    return profile_payload(db, user)


@app.post("/api/contents")
def save_content(
    payload: TextInput,
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    require_publication(db)
    content = db.query(Content).filter(Content.ID_USER == user.ID).first()
    if not content:
        content = Content(ID_USER=user.ID)
        db.add(content)
        db.commit()
        db.refresh(content)
    if payload.row_version is not None and payload.row_version != content.ROW_VERSION:
        raise HTTPException(status_code=409, detail="Le contenu a été modifié. Rechargez l’aperçu.")
    content.TEXTE = payload.texte
    content.DATE_MODIFICATION = datetime.now()
    content.ROW_VERSION += 1
    db.commit()
    db.refresh(content)
    log_activity(db, "ENREGISTREMENT_TEXTE", f"CONTENU={content.ID_CONTENU}")
    return {"texte": content.TEXTE, "rowVersion": content.ROW_VERSION,
            "statut": content.STATUT}


@app.post("/api/photos/upload")
async def upload_photo(
    order: int,
    idempotence_key: str = Query(min_length=1, max_length=100),
    file: UploadFile = File(...),
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    require_publication(db)
    if order < 1 or order > MAX_PHOTOS_PER_CONTENT:
        raise HTTPException(
            status_code=422,
            detail=f"La position doit être comprise entre 1 et {MAX_PHOTOS_PER_CONTENT}.",
        )
    content = db.query(Content).filter(Content.ID_USER == user.ID).first()
    if not content:
        raise HTTPException(status_code=404, detail="Contenu introuvable.")
    existing = db.query(Photo).filter(Photo.IDEMPOTENCE_KEY == idempotence_key).first()
    if existing:
        return {
            "name": existing.NOM_FICHIER,
            "order": existing.ORDRE,
            "status": existing.STATUT,
            "idempotent": True,
        }

    data = await file.read()
    if len(data) > 5 * 1024 * 1024:
        raise HTTPException(status_code=413, detail="Une photo ne doit pas dépasser 5 Mo.")
    allowed_types = {"image/jpeg": ".jpg", "image/png": ".png", "image/webp": ".webp"}
    if file.content_type not in allowed_types:
        raise HTTPException(status_code=422, detail="Format accepté : JPG, JPEG, PNG ou WebP.")
    try:
        image = Image.open(io.BytesIO(data))
        image.verify()
    except Exception:
        raise HTTPException(status_code=422, detail="Le fichier ne contient pas une image valide.")

    filename = f"{secrets.token_hex(16)}{allowed_types[file.content_type]}"
    original_path = ORIGINALS / filename
    original_path.write_bytes(data)

    try:
        with Image.open(original_path) as image:
            image.load()
            thumbnail = image.copy()
            thumbnail.thumbnail((480, 480))
            if thumbnail.mode not in ("RGB", "L"):
                thumbnail = thumbnail.convert("RGB")
            thumb_name = f"{original_path.stem}_thumb{original_path.suffix}"
            thumbnail.save(THUMBNAILS / thumb_name, quality=82)
    except Exception:
        original_path.unlink(missing_ok=True)
        raise HTTPException(status_code=422, detail="Impossible de traiter cette image.")

    old = db.query(Photo).filter(Photo.ID_CONTENU == content.ID_CONTENU, Photo.ORDRE == order).first()
    if old:
        db.delete(old)
        db.flush()
    photo = Photo(
        ID_CONTENU=content.ID_CONTENU,
        NOM_FICHIER=filename,
        CHEMIN_FICHIER=str(original_path),
        TYPE_MIME=file.content_type,
        TAILLE=len(data),
        ORDRE=order,
        STATUT="PRETE",
        IDEMPOTENCE_KEY=idempotence_key,
    )
    db.add(photo)
    content.DATE_MODIFICATION = datetime.now()
    db.commit()
    db.refresh(photo)
    log_activity(db, "AJOUT_PHOTO", f"CONTENU={content.ID_CONTENU};ORDRE={order}")
    return {
        "name": photo.NOM_FICHIER,
        "order": photo.ORDRE,
        "status": photo.STATUT,
        "idempotent": False,
    }


@app.delete("/api/photos/{photo_name}")
def delete_photo(
    photo_name: str,
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    require_publication(db)
    photo = (
        db.query(Photo)
        .join(Content)
        .filter(
            Photo.NOM_FICHIER == photo_name,
            Content.ID_USER == user.ID,
        )
        .first()
    )
    if not photo:
        raise HTTPException(status_code=404, detail="Photo introuvable.")
    original = Path(photo.CHEMIN_FICHIER)
    thumbnail = THUMBNAILS / f"{original.stem}_thumb{original.suffix}"
    db.delete(photo)
    db.commit()
    original.unlink(missing_ok=True)
    thumbnail.unlink(missing_ok=True)
    log_activity(db, "SUPPRESSION_PHOTO", f"PHOTO={photo_id}")
    return {"deleted": True}


@app.get("/api/contents/preview")
def preview(
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    return profile_payload(db, user)


@app.get("/api/admin/users/{user_id}/preview", dependencies=[Depends(get_admin)])
def admin_preview(user_id: int, db: Session = Depends(get_db)):
    user = db.query(User).filter(
        User.ID == user_id,
        User.IS_DELETED.is_(False),
    ).first()
    if not user:
        raise HTTPException(status_code=404, detail="Utilisateur introuvable.")
    return profile_payload(db, user)


@app.post("/api/contents/validate")
def validate_content(
    user: User = Depends(require_account_user),
    db: Session = Depends(get_db),
):
    require_publication(db)
    content = (
        db.query(Content)
        .filter(
            Content.ID_USER == user.ID,
        )
        .first()
    )
    if not content:
        raise HTTPException(status_code=404, detail="Contenu introuvable.")
    if content.STATUT != "VALIDE":
        now = datetime.now()
        content.STATUT = "VALIDE"
        content.DATE_MODIFICATION = now
        content.ROW_VERSION += 1
    db.commit()
    log_activity(db, "VALIDATION_CONTENU", f"CONTENU={content.ID_CONTENU}")
    return {"statut": content.STATUT}


@app.post("/api/admin/login")
def admin_login(payload: AdminLogin):
    if payload.password != ADMIN_PASSWORD:
        raise HTTPException(status_code=401, detail="Mot de passe incorrect.")
    return {"token": create_admin_token()}


@app.get("/api/admin/dashboard", dependencies=[Depends(get_admin)])
def dashboard(
    page: int = Query(1, ge=1),
    page_size: int = Query(100, ge=0, le=200),
    db: Session = Depends(get_db),
):
    active_users = User.IS_DELETED.is_(False)
    users = db.query(User).filter(active_users).count()
    validated = (
        db.query(Content)
        .join(User)
        .filter(active_users, Content.STATUT == "VALIDE")
        .count()
    )
    pending = (
        db.query(Content)
        .join(User)
        .filter(active_users, Content.STATUT != "VALIDE")
        .count()
    )
    texts = (
        db.query(Content)
        .join(User)
        .filter(
            active_users,
            Content.TEXTE != "",
            Content.TEXTE.is_not(None),
        )
        .count()
    )
    photos = (
        db.query(Photo)
        .join(Content)
        .join(User)
        .filter(active_users)
        .count()
    )
    upload_errors = (
        db.query(Photo)
        .join(Content)
        .join(User)
        .filter(active_users, Photo.STATUT == "ERREUR")
        .count()
    )
    publication = get_publication(db)
    users_pages = (
        1 if page_size == 0 else max(1, (users + page_size - 1) // page_size)
    )
    page = min(page, users_pages)
    users_query = (
        db.query(User)
        .options(selectinload(User.contents))
        .filter(active_users)
        .order_by(User.DATE_CREATION.desc(), User.ID.desc())
    )
    if page_size == 0:
        page_users = users_query.all()
    else:
        page_users = (
            users_query.offset((page - 1) * page_size).limit(page_size).all()
        )

    users_list = []
    for user in page_users:
        content = user.contents[0] if user.contents else None
        users_list.append(
            {
                "id": user.ID,
                "code": user.CODE_USER,
                "nom": user.NOM,
                "prenoms": user.PRENOMS,
                "telephone": user.TELEPHONE,
                "dateCreation": user.DATE_CREATION.isoformat()
                if user.DATE_CREATION
                else None,
                "statut": content.STATUT if content else "BROUILLON",
                "dateModification": user.DATE_MODIFICATION.isoformat()
                if user.DATE_MODIFICATION
                else None,
            }
        )
    return {
        "totalUsers": users,
        "validated": validated,
        "pending": pending,
        "texts": texts,
        "photos": photos,
        "uploadErrors": upload_errors,
        "publicationActive": publication.PUBLICATION_ACTIVE,
        "usersList": users_list,
        "usersTotal": users,
        "usersPage": page,
        "usersPageSize": page_size,
        "usersPages": users_pages,
    }


@app.get("/api/admin/recycle", dependencies=[Depends(get_admin)])
def recycle_bin(db: Session = Depends(get_db)):
    deleted_users = (
        db.query(User)
        .options(selectinload(User.contents).selectinload(Content.photos))
        .filter(User.IS_DELETED.is_(True))
        .order_by(User.DELETED_AT.desc())
        .all()
    )
    entries = []
    for user in deleted_users:
        content = user.contents[0] if user.contents else None
        entries.append(
            {
                "id": user.ID,
                "code": user.CODE_USER,
                "nom": user.NOM,
                "prenoms": user.PRENOMS,
                "telephone": user.TELEPHONE,
                "texte": content.TEXTE or "" if content else "",
                "photoCount": len(content.photos) if content else 0,
                "dateSuppression": user.DELETED_AT.isoformat()
                if user.DELETED_AT
                else None,
                "statut": content.STATUT if content else "BROUILLON",
            }
        )
    return entries


@app.delete(
    "/api/admin/users/{user_id}/recycle",
    dependencies=[Depends(get_admin)],
)
def move_user_to_recycle(user_id: int, db: Session = Depends(get_db)):
    moved = []
    recycle_directory = RECYCLE_ROOT / str(user_id)
    recycle_directory_existed = recycle_directory.exists()

    try:
        with db.begin():
            user = (
                db.query(User)
                .filter(User.ID == user_id)
                .with_for_update()
                .first()
            )
            if not user:
                raise HTTPException(status_code=404, detail="Inscription introuvable.")
            if user.IS_DELETED:
                raise HTTPException(
                    status_code=409,
                    detail="Cette inscription se trouve déjà dans la corbeille.",
                )

            content = (
                db.query(Content)
                .filter(Content.ID_USER == user_id)
                .with_for_update()
                .first()
            )
            photos = (
                db.query(Photo)
                .filter(Photo.ID_CONTENU == content.ID_CONTENU)
                .with_for_update()
                .order_by(Photo.ORDRE)
                .all()
                if content
                else []
            )
            file_moves, archived_paths, _ = _plan_recycle_file_moves(
                user_id, photos, restoring=False
            )
            for source, destination in file_moves:
                _move_file(source, destination)
                moved.append((source, destination))

            for photo in photos:
                photo.CHEMIN_FICHIER = archived_paths[photo.ID_PHOTO]
            user.IS_DELETED = True
            user.DELETED_AT = datetime.now()
            user.ROW_VERSION += 1
            db.add(
                Activity(
                    ACTION="INSCRIPTION_MISE_EN_CORBEILLE",
                    DETAILS=f"USER_ID={user.ID};CODE={user.CODE_USER}",
                )
            )
    except HTTPException:
        rollback_errors = _rollback_file_moves(moved)
        if rollback_errors:
            logger.error(
                "Rollback incomplet pour la mise en corbeille de l’inscription %s: %s",
                user_id,
                "; ".join(str(error) for error in rollback_errors),
            )
            raise HTTPException(
                status_code=500,
                detail="La suppression a échoué et le retour des fichiers est incomplet. Contactez l’administrateur.",
            )
        if not recycle_directory_existed:
            _remove_empty_recycle_directory(recycle_directory)
        raise
    except Exception as error:
        rollback_errors = _rollback_file_moves(moved)
        if rollback_errors:
            logger.error(
                "Rollback incomplet pour la mise en corbeille de l’inscription %s: %s",
                user_id,
                "; ".join(str(item) for item in rollback_errors),
            )
            raise HTTPException(
                status_code=500,
                detail="La suppression a échoué et le retour des fichiers est incomplet. Contactez l’administrateur.",
            ) from error
        if not recycle_directory_existed:
            _remove_empty_recycle_directory(recycle_directory)
        if isinstance(error, (FileNotFoundError, FileExistsError)):
            raise HTTPException(
                status_code=409,
                detail="Un fichier est manquant ou existe déjà; l’inscription n’a pas été modifiée.",
            ) from error
        logger.exception("Échec de mise en corbeille pour l’inscription %s.", user_id)
        raise HTTPException(
            status_code=500,
            detail="Impossible de déplacer cette inscription vers la corbeille.",
        ) from error

    return {
        "deleted": True,
        "id": user_id,
        "message": "L’inscription a été déplacée vers la corbeille.",
    }


@app.post(
    "/api/admin/recycle/{user_id}/restore",
    dependencies=[Depends(get_admin)],
)
def restore_recycled_user(user_id: int, db: Session = Depends(get_db)):
    moved = []
    recycle_directory = RECYCLE_ROOT / str(user_id)

    try:
        with db.begin():
            user = (
                db.query(User)
                .filter(
                    User.ID == user_id,
                    User.IS_DELETED.is_(True),
                )
                .with_for_update()
                .first()
            )
            if not user:
                raise HTTPException(
                    status_code=404,
                    detail="Inscription supprimée introuvable dans la corbeille.",
                )

            content = (
                db.query(Content)
                .filter(Content.ID_USER == user_id)
                .with_for_update()
                .first()
            )
            photos = (
                db.query(Photo)
                .filter(Photo.ID_CONTENU == content.ID_CONTENU)
                .with_for_update()
                .order_by(Photo.ORDRE)
                .all()
                if content
                else []
            )
            file_moves, restored_paths, _ = _plan_recycle_file_moves(
                user_id, photos, restoring=True
            )
            for source, destination in file_moves:
                _move_file(source, destination)
                moved.append((source, destination))

            for photo in photos:
                photo.CHEMIN_FICHIER = restored_paths[photo.ID_PHOTO]
            user.IS_DELETED = False
            user.DELETED_AT = None
            user.ROW_VERSION += 1
            db.add(
                Activity(
                    ACTION="INSCRIPTION_RESTAUREE",
                    DETAILS=f"USER_ID={user.ID};CODE={user.CODE_USER}",
                )
            )
    except HTTPException:
        rollback_errors = _rollback_file_moves(moved)
        if rollback_errors:
            logger.error(
                "Rollback incomplet pour la restauration de l’inscription %s: %s",
                user_id,
                "; ".join(str(error) for error in rollback_errors),
            )
            raise HTTPException(
                status_code=500,
                detail="La restauration a échoué et le retour des fichiers est incomplet. Contactez l’administrateur.",
            )
        raise
    except Exception as error:
        rollback_errors = _rollback_file_moves(moved)
        if rollback_errors:
            logger.error(
                "Rollback incomplet pour la restauration de l’inscription %s: %s",
                user_id,
                "; ".join(str(item) for item in rollback_errors),
            )
            raise HTTPException(
                status_code=500,
                detail="La restauration a échoué et le retour des fichiers est incomplet. Contactez l’administrateur.",
            ) from error
        if isinstance(error, (FileNotFoundError, FileExistsError)):
            raise HTTPException(
                status_code=409,
                detail="Un fichier est manquant ou existe déjà; l’inscription reste dans la corbeille.",
            ) from error
        logger.exception("Échec de restauration pour l’inscription %s.", user_id)
        raise HTTPException(
            status_code=500,
            detail="Impossible de restaurer cette inscription.",
        ) from error

    _remove_empty_recycle_directory(recycle_directory)
    return {
        "restored": True,
        "id": user_id,
        "message": "L’inscription a été restaurée.",
    }


@app.delete(
    "/api/admin/recycle/{user_id}",
    dependencies=[Depends(get_admin)],
)
def permanently_delete_recycled_user(user_id: int, db: Session = Depends(get_db)):
    recycle_directory = RECYCLE_ROOT / str(user_id)
    staged_directory = None

    def restore_staged_directory():
        if staged_directory is None or not staged_directory.exists():
            return
        try:
            os.rename(staged_directory, recycle_directory)
        except OSError as error:
            logger.exception(
                "Impossible de rétablir le dossier de corbeille de l’inscription %s.",
                user_id,
            )
            raise HTTPException(
                status_code=500,
                detail="La suppression a échoué et le dossier de corbeille n’a pas pu être rétabli.",
            ) from error

    try:
        with db.begin():
            user = (
                db.query(User)
                .filter(
                    User.ID == user_id,
                    User.IS_DELETED.is_(True),
                )
                .with_for_update()
                .first()
            )
            if not user:
                raise HTTPException(
                    status_code=404,
                    detail="Inscription supprimée introuvable dans la corbeille.",
                )

            content = (
                db.query(Content)
                .filter(Content.ID_USER == user_id)
                .with_for_update()
                .first()
            )
            photos = (
                db.query(Photo)
                .filter(Photo.ID_CONTENU == content.ID_CONTENU)
                .with_for_update()
                .all()
                if content
                else []
            )
            archived_originals = recycle_directory / "originals"
            for photo in photos:
                if not _is_within(Path(photo.CHEMIN_FICHIER), archived_originals):
                    raise HTTPException(
                        status_code=409,
                        detail="Le chemin d’une photo ne correspond pas à son emplacement dans la corbeille.",
                    )

            if recycle_directory.is_symlink():
                raise HTTPException(
                    status_code=409,
                    detail="Le dossier de corbeille n’est pas valide.",
                )
            if recycle_directory.exists():
                if not recycle_directory.is_dir() or not _is_within(
                    recycle_directory, RECYCLE_ROOT
                ):
                    raise HTTPException(
                        status_code=409,
                        detail="Le dossier de corbeille n’est pas valide.",
                    )
                staged_directory = RECYCLE_ROOT / (
                    f".purge-{user_id}-{secrets.token_hex(8)}"
                )
                os.rename(recycle_directory, staged_directory)

            for photo in photos:
                db.delete(photo)
            if content:
                db.delete(content)
            db.delete(user)
            db.add(
                Activity(
                    ACTION="INSCRIPTION_SUPPRIMEE_DEFINITIVEMENT",
                    DETAILS=f"USER_ID={user.ID};CODE={user.CODE_USER}",
                )
            )
    except HTTPException:
        restore_staged_directory()
        raise
    except Exception as error:
        restore_staged_directory()
        logger.exception(
            "Échec de suppression définitive de l’inscription %s.", user_id
        )
        raise HTTPException(
            status_code=500,
            detail="Impossible de supprimer définitivement cette inscription.",
        ) from error

    if staged_directory is not None:
        try:
            shutil.rmtree(staged_directory)
        except OSError as error:
            logger.exception(
                "L’inscription %s a été supprimée, mais son dossier de corbeille n’a pas pu être effacé.",
                user_id,
            )
            raise HTTPException(
                status_code=500,
                detail="L’inscription a été supprimée, mais ses fichiers de corbeille n’ont pas pu être effacés.",
            ) from error

    return {
        "deleted": True,
        "id": user_id,
        "message": "L’inscription a été supprimée définitivement.",
    }


@app.put("/api/admin/publication", dependencies=[Depends(get_admin)])
def set_publication(payload: PublicationInput, db: Session = Depends(get_db)):
    publication = get_publication(db)
    publication.PUBLICATION_ACTIVE = payload.active
    publication.MESSAGE_FERMETURE = payload.message
    if payload.active:
        publication.DATE_PUBLICATION = datetime.now()
    else:
        publication.DATE_ARRET = datetime.now()
    db.commit()
    log_activity(db, "PUBLICATION_MODIFIEE", "ACTIVE" if payload.active else "ARRETEE")
    return {"active": payload.active, "message": payload.message}
