from sqlalchemy import (
    BigInteger,
    Boolean,
    Column,
    CheckConstraint,
    DateTime,
    ForeignKey,
    Index,
    Integer,
    String,
    Text,
)
from sqlalchemy.orm import relationship
from sqlalchemy.sql import func

from .database import Base

ID_TYPE = BigInteger().with_variant(Integer, "sqlite")


class Publication(Base):
    __tablename__ = "PARAMETRES_APPLICATION"
    ID = Column(Integer, primary_key=True)
    PUBLICATION_ACTIVE = Column(Boolean, nullable=False, default=True)
    DATE_PUBLICATION = Column(DateTime, nullable=True)
    DATE_ARRET = Column(DateTime, nullable=True)
    MESSAGE_FERMETURE = Column(String(500), nullable=True)


class Administrator(Base):
    __tablename__ = "ADMINISTRATEURS"
    ID = Column(ID_TYPE, primary_key=True)
    LOGIN = Column(String(100), unique=True, nullable=False)
    MOT_DE_PASSE_HASH = Column(String(255), nullable=False)
    ACTIF = Column(Boolean, nullable=False, default=True, server_default="1")
    DATE_CREATION = Column(DateTime, nullable=False, server_default=func.now())


class User(Base):
    __tablename__ = "UTILISATEURS"
    ID = Column(ID_TYPE, primary_key=True)
    CODE_USER = Column(String(12), unique=True, nullable=False)
    NOM = Column(String(100), nullable=False)
    PRENOMS = Column(String(150), nullable=False)
    TELEPHONE = Column(String(20), unique=True, nullable=False)
    DATE_CREATION = Column(DateTime, nullable=False, server_default=func.now())
    DATE_MODIFICATION = Column(DateTime, nullable=False, server_default=func.now())
    ACTIF = Column(Boolean, nullable=False, default=True)
    IS_DELETED = Column(Boolean, nullable=False, default=False, server_default="0")
    DELETED_AT = Column(DateTime, nullable=True)
    ROW_VERSION = Column(BigInteger, nullable=False, default=1, server_default="1")
    contents = relationship("Content", back_populates="user")


class Content(Base):
    __tablename__ = "CONTENUS"
    ID_CONTENU = Column(ID_TYPE, primary_key=True)
    ID_USER = Column(ID_TYPE, ForeignKey("UTILISATEURS.ID"), nullable=False, unique=True)
    TEXTE = Column(Text, nullable=True)
    STATUT = Column(String(20), nullable=False, default="BROUILLON")
    DATE_CREATION = Column(DateTime, nullable=False, server_default=func.now())
    DATE_MODIFICATION = Column(DateTime, nullable=False, server_default=func.now())
    ROW_VERSION = Column(BigInteger, nullable=False, default=1, server_default="1")
    user = relationship("User", back_populates="contents")
    photos = relationship("Photo", back_populates="content", cascade="all, delete-orphan")


class Photo(Base):
    __tablename__ = "PHOTOS"
    ID_PHOTO = Column(ID_TYPE, primary_key=True)
    ID_CONTENU = Column(ID_TYPE, ForeignKey("CONTENUS.ID_CONTENU"), nullable=False)
    NOM_FICHIER = Column(String(255), nullable=False)
    CHEMIN_FICHIER = Column(String(500), nullable=False)
    TYPE_MIME = Column(String(50), nullable=False)
    TAILLE = Column(BigInteger, nullable=False)
    ORDRE = Column(Integer, nullable=False)
    STATUT = Column(String(20), nullable=False, default="PRETE")
    IDEMPOTENCE_KEY = Column(String(100), nullable=True)
    DATE_CREATION = Column(DateTime, nullable=False, server_default=func.now())
    content = relationship("Content", back_populates="photos")


class Activity(Base):
    __tablename__ = "JOURNAL_ACTIVITES"
    ID = Column(ID_TYPE, primary_key=True)
    ACTION = Column(String(100), nullable=False)
    DETAILS = Column(Text, nullable=True)
    DATE_CREATION = Column(DateTime, nullable=False, server_default=func.now())


class DeviceSession(Base):
    __tablename__ = "QC_DEVICE_SESSION"
    ID = Column(ID_TYPE, primary_key=True)
    TOKEN_HASH = Column(String(128), nullable=False, unique=True)
    DATE_CREATION = Column(DateTime, nullable=False)
    DATE_DERNIERE_INSCRIPTION = Column(DateTime, nullable=True)
    DATE_PROCHAINE_INSCRIPTION = Column(DateTime, nullable=True)
    ACTIVE = Column(Boolean, nullable=False, default=True, server_default="1")
    __table_args__ = (
        Index("IX_QC_DEVICE_SESSION_DATE_CREATION", "DATE_CREATION"),
    )


class AccountAccessSession(Base):
    __tablename__ = "QC_ACCOUNT_ACCESS_SESSION"
    ID = Column(ID_TYPE, primary_key=True)
    ID_USER = Column(
        ID_TYPE,
        ForeignKey("UTILISATEURS.ID"),
        nullable=False,
    )
    TOKEN_HASH = Column(String(128), nullable=False, unique=True)
    DATE_CREATION = Column(DateTime, nullable=False)
    DATE_EXPIRATION = Column(DateTime, nullable=False)
    ACTIVE = Column(Boolean, nullable=False, default=True, server_default="1")
    __table_args__ = (
        Index("IX_QC_ACCOUNT_ACCESS_SESSION_USER", "ID_USER"),
        Index("IX_QC_ACCOUNT_ACCESS_SESSION_EXPIRATION", "DATE_EXPIRATION"),
    )


class AccountRecoveryCode(Base):
    __tablename__ = "QC_ACCOUNT_RECOVERY_CODE"
    ID = Column(ID_TYPE, primary_key=True)
    ID_USER = Column(
        ID_TYPE,
        ForeignKey("UTILISATEURS.ID"),
        nullable=False,
        unique=True,
    )
    CODE_HASH = Column(String(64), nullable=False)
    CODE_SALT = Column(String(32), nullable=False)
    CODE_DISPLAY = Column(String(6), nullable=True)
    DATE_ISSUED = Column(DateTime, nullable=False)
    DATE_EXPIRATION = Column(DateTime, nullable=False)
    ATTEMPTS = Column(Integer, nullable=False, default=0, server_default="0")
    USED_AT = Column(DateTime, nullable=True)
    LOCKOUT_UNTIL = Column(DateTime, nullable=True)


class AppConfiguration(Base):
    __tablename__ = "QC_APP_CONFIG"
    ID = Column(Integer, primary_key=True)
    THEME = Column(String(10), nullable=False, default="light", server_default="'light'")
    DATE_MODIFICATION = Column(DateTime, nullable=False, server_default=func.now())
    __table_args__ = (
        CheckConstraint("ID = 1", name="CK_QC_APP_CONFIG_SINGLETON"),
        CheckConstraint(
            "THEME IN ('green', 'light', 'dark', 'midnight', 'black', 'floral')",
            name="CK_QC_APP_CONFIG_THEME",
        ),
    )

