import os
import io
import sys
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
from pathlib import Path

os.environ["DATABASE_URL"] = "sqlite://"
test_root = tempfile.TemporaryDirectory()
os.environ["STORAGE_ROOT"] = str(Path(test_root.name) / "storage")
os.environ["RECYCLE_ROOT"] = str(Path(test_root.name) / "recycle")
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from fastapi.testclient import TestClient
from PIL import Image
from sqlalchemy import create_engine
from sqlalchemy.orm import sessionmaker

from app import main
from app.database import Base
from app.models import (
    AccountRecoveryCode,
    AppConfiguration,
    DeviceSession,
    Publication,
    User,
)


class RegistrationFlowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.engine = create_engine(
            f"sqlite:///{Path(test_root.name) / 'registration-test.db'}",
            connect_args={"check_same_thread": False},
        )
        cls.session_factory = sessionmaker(bind=cls.engine)

        def override_get_db():
            db = cls.session_factory()
            try:
                yield db
            finally:
                db.close()

        main.app.dependency_overrides[main.get_db] = override_get_db

    @classmethod
    def tearDownClass(cls):
        main.app.dependency_overrides.clear()
        cls.engine.dispose()
        test_root.cleanup()

    def setUp(self):
        Base.metadata.drop_all(self.engine)
        Base.metadata.create_all(self.engine)
        with self.session_factory() as db:
            db.add(Publication(ID=1, PUBLICATION_ACTIVE=True))
            db.commit()
        self.client = TestClient(main.app)

    def tearDown(self):
        self.client.close()

    def test_session_token_is_cookie_only_and_hashed_in_database(self):
        response = self.client.get(
            "/api/registration/session",
            headers={"x-forwarded-proto": "https"},
        )

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json()["remainingSeconds"], 0)
        self.assertNotIn("token", response.json())
        self.assertIn("HttpOnly", response.headers["set-cookie"])
        self.assertIn("SameSite=lax", response.headers["set-cookie"])
        self.assertIn("Max-Age=2592000", response.headers["set-cookie"])
        self.assertIn("Secure", response.headers["set-cookie"])

        token = self.client.cookies.get(main.DEVICE_SESSION_COOKIE)
        self.assertTrue(token)
        self.assertNotIn(token, response.text)
        with self.session_factory() as db:
            device_session = db.query(DeviceSession).one()
            self.assertEqual(device_session.TOKEN_HASH, main.hash_device_token(token))
            self.assertNotEqual(device_session.TOKEN_HASH, token)
            self.assertTrue(device_session.ACTIVE)

    def test_registration_requires_cookie_and_starts_server_cooldown(self):
        profile = {
            "nom": "Test",
            "prenoms": "Utilisateur",
            "telephone": "+261 34 00 000 00",
        }

        missing_session = self.client.post("/api/users/register", json=profile)
        self.assertEqual(missing_session.status_code, 401)

        self.client.get("/api/registration/session")
        created = self.client.post("/api/users/register", json=profile)

        self.assertEqual(created.status_code, 200)
        self.assertEqual(created.json()["telephone"], "261340000000")
        self.assertEqual(created.json()["cooldownSeconds"], 300)

        blocked = self.client.post(
            "/api/users/register",
            json={**profile, "telephone": "261340000001"},
        )
        self.assertEqual(blocked.status_code, 429)
        self.assertEqual(blocked.json()["detail"]["code"], "registration_cooldown")
        self.assertGreater(blocked.json()["detail"]["remaining_seconds"], 0)

    def test_return_click_persists_cooldown_and_expiration_allows_registration(self):
        self.client.get("/api/registration/session")
        self.client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Utilisateur",
                "telephone": "0340000001",
            },
        )

        started = self.client.post("/api/registration/cooldown")
        token = self.client.cookies.get(main.DEVICE_SESSION_COOKIE)
        with TestClient(
            main.app,
            cookies={main.DEVICE_SESSION_COOKIE: token},
        ) as reopened_client:
            refreshed = reopened_client.get("/api/registration/session")

        self.assertEqual(started.status_code, 200)
        self.assertEqual(started.json()["remainingSeconds"], 300)
        self.assertGreater(refreshed.json()["remainingSeconds"], 0)

        with self.session_factory() as db:
            device_session = db.query(DeviceSession).one()
            device_session.DATE_PROCHAINE_INSCRIPTION = main.utc_now() - timedelta(seconds=1)
            db.commit()

        available = self.client.get("/api/registration/session")
        self.assertEqual(available.json()["remainingSeconds"], 0)
        created = self.client.post(
            "/api/users/register",
            json={
                "nom": "Nouveau",
                "prenoms": "Profil",
                "telephone": "0340000002",
            },
        )
        self.assertEqual(created.status_code, 200)

    def test_phone_uniqueness_remains_enforced_across_sessions(self):
        profile = {
            "nom": "Test",
            "prenoms": "Utilisateur",
            "telephone": "+261 34 00 000 00",
        }
        self.client.get("/api/registration/session")
        created = self.client.post("/api/users/register", json=profile)
        self.assertEqual(created.status_code, 200)

        other_client = TestClient(main.app)
        try:
            other_client.get("/api/registration/session")
            duplicate = other_client.post(
                "/api/users/register",
                json={**profile, "telephone": "261340000000"},
            )
        finally:
            other_client.close()

        self.assertEqual(duplicate.status_code, 409)
        self.assertIn("existe déjà", duplicate.json()["detail"])

    def test_account_data_requires_a_temporary_authorized_session(self):
        registration_client = self.client
        registration_client.get("/api/registration/session")
        created = registration_client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Sécurisé",
                "telephone": "0340000013",
            },
        )
        self.assertEqual(created.status_code, 200)
        self.assertNotIn("id", created.json())
        self.assertNotIn("id", created.json()["content"])
        self.assertIn(main.ACCOUNT_SESSION_COOKIE, registration_client.cookies)

        saved = registration_client.post(
            "/api/contents",
            json={"texte": "Texte privé", "row_version": created.json()["content"]["rowVersion"]},
        )
        self.assertEqual(saved.status_code, 200)

        anonymous = TestClient(main.app)
        try:
            self.assertEqual(anonymous.get("/api/account/session").status_code, 401)
            self.assertEqual(anonymous.put(
                "/api/users/me",
                json={
                    "nom": "Intrus",
                    "prenoms": "Test",
                    "telephone": "0340000013",
                },
            ).status_code, 401)
            self.assertEqual(anonymous.post(
                "/api/contents",
                json={"texte": "Modification non autorisée"},
            ).status_code, 401)
        finally:
            anonymous.close()

    def test_admin_issued_recovery_code_is_temporary_and_one_time(self):
        self.client.get("/api/registration/session")
        registered = self.client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Récupération",
                "telephone": "0340000014",
            },
        )
        self.assertEqual(registered.status_code, 200)
        self.client.post(
            "/api/contents",
            json={
                "texte": "Contenu existant",
                "row_version": registered.json()["content"]["rowVersion"],
            },
        )

        payload = {"telephone": "0340000014"}
        unauthorized_issue = TestClient(main.app)
        try:
            forbidden = unauthorized_issue.post(
                "/api/admin/account-recovery-codes",
                json=payload,
            )
        finally:
            unauthorized_issue.close()
        self.assertEqual(forbidden.status_code, 401)

        admin_headers = {
            "Authorization": f"Bearer {main.create_admin_token()}",
        }
        issued = self.client.post(
            "/api/admin/account-recovery-codes",
            json=payload,
            headers=admin_headers,
        )
        self.assertEqual(issued.status_code, 200)
        recovery_code = issued.json()["recoveryCode"]
        self.assertEqual(len(recovery_code), 6)
        self.assertRegex(recovery_code, r"^[0-9]{6}$")
        self.assertEqual(issued.json()["expiresInSeconds"], main.ACCOUNT_RECOVERY_CODE_TTL_SECONDS)

        active_codes = self.client.get(
            "/api/admin/account-recovery-codes",
            headers=admin_headers,
        )
        self.assertEqual(active_codes.status_code, 200)
        self.assertTrue(any(
            row["telephone"] == "0340000014"
            and row["code"] == recovery_code
            for row in active_codes.json()
        ))

        recovery_client = TestClient(main.app)
        try:
            wrong_code = "999999" if recovery_code != "999999" else "000000"
            failed = recovery_client.post(
                "/api/account-recovery/verify",
                json={**payload, "code": wrong_code},
            )
            unknown_account = recovery_client.post(
                "/api/account-recovery/verify",
                json={"telephone": "0340000099", "code": recovery_code},
            )
            self.assertEqual(failed.status_code, 401)
            self.assertEqual(unknown_account.status_code, 401)
            self.assertEqual(
                failed.json()["detail"]["attempts_remaining"],
                main.ACCOUNT_RECOVERY_MAX_ATTEMPTS - 1,
            )
            self.assertIn("incorrect", failed.json()["detail"]["message"])

            verified = recovery_client.post(
                "/api/account-recovery/verify",
                json={**payload, "code": recovery_code},
            )
            self.assertEqual(verified.status_code, 200)
            self.assertNotIn("id", verified.json())
            self.assertEqual(verified.json()["content"]["texte"], "Contenu existant")
            self.assertEqual(
                recovery_client.get("/api/account/session").status_code,
                200,
            )
            active_after_use = self.client.get(
                "/api/admin/account-recovery-codes",
                headers=admin_headers,
            )
            self.assertFalse(any(
                row["telephone"] == "0340000014"
                for row in active_after_use.json()
            ))
            reused = recovery_client.post(
                "/api/account-recovery/verify",
                json={**payload, "code": recovery_code},
            )
            self.assertEqual(reused.status_code, 401)
        finally:
            recovery_client.close()

        limited = self.client.post(
            "/api/admin/account-recovery-codes",
            json=payload,
            headers=admin_headers,
        )
        self.assertEqual(limited.status_code, 429)

    def test_public_request_appears_in_admin_recovery_table(self):
        self.client.get("/api/registration/session")
        self.client.post(
            "/api/users/register",
            json={
                "nom": "Marie",
                "prenoms": "Rasoanaivo",
                "telephone": "0340000017",
            },
        )
        public_client = TestClient(main.app)
        try:
            requested = public_client.post(
                "/api/account-recovery/request",
                json={"telephone": "0340000017"},
            )
            self.assertEqual(requested.status_code, 200)
            self.assertTrue(requested.json()["requested"])
        finally:
            public_client.close()

        headers = {"Authorization": f"Bearer {main.create_admin_token()}"}
        active_codes = self.client.get(
            "/api/admin/account-recovery-codes",
            headers=headers,
        )
        self.assertEqual(active_codes.status_code, 200)
        row = next(
            (
                item
                for item in active_codes.json()
                if item["telephone"] == "0340000017"
            ),
            None,
        )
        self.assertIsNotNone(row)
        self.assertEqual(row["nom"], "Marie")
        self.assertEqual(row["prenoms"], "Rasoanaivo")
        self.assertRegex(row["code"], r"^[0-9]{6}$")
        expires_at = datetime.fromisoformat(row["expiresAt"])
        self.assertIsNotNone(expires_at.tzinfo)
        self.assertGreater(expires_at, main.utc_now().replace(tzinfo=expires_at.tzinfo))

    def test_expired_recovery_code_is_removed_from_admin_list(self):
        self.client.get("/api/registration/session")
        self.client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Expiration",
                "telephone": "0340000016",
            },
        )
        headers = {"Authorization": f"Bearer {main.create_admin_token()}"}
        issued = self.client.post(
            "/api/admin/account-recovery-codes",
            json={"telephone": "0340000016"},
            headers=headers,
        )
        self.assertEqual(issued.status_code, 200)

        with self.session_factory() as db:
            recovery = db.query(AccountRecoveryCode).join(User).filter(
                User.TELEPHONE == "0340000016",
            ).one()
            recovery.DATE_EXPIRATION = main.utc_now() - timedelta(seconds=1)
            db.commit()

        active_codes = self.client.get(
            "/api/admin/account-recovery-codes",
            headers=headers,
        )
        self.assertEqual(active_codes.status_code, 200)
        self.assertFalse(any(
            row["telephone"] == "0340000016"
            for row in active_codes.json()
        ))

    def test_recovery_code_stops_accepting_attempts_after_limit(self):
        self.client.get("/api/registration/session")
        self.client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Limite",
                "telephone": "0340000015",
            },
        )
        headers = {"Authorization": f"Bearer {main.create_admin_token()}"}
        issued = self.client.post(
            "/api/admin/account-recovery-codes",
            json={"telephone": "0340000015"},
            headers=headers,
        )
        code = issued.json()["recoveryCode"]
        wrong_code = "999999" if code != "999999" else "000000"
        recovery_client = TestClient(main.app)
        try:
            for attempt in range(main.ACCOUNT_RECOVERY_MAX_ATTEMPTS - 1):
                rejected = recovery_client.post(
                    "/api/account-recovery/verify",
                    json={"telephone": "0340000015", "code": wrong_code},
                )
                self.assertEqual(rejected.status_code, 401)
                self.assertEqual(
                    rejected.json()["detail"]["attempts_remaining"],
                    main.ACCOUNT_RECOVERY_MAX_ATTEMPTS - attempt - 1,
                )

            rejected = recovery_client.post(
                "/api/account-recovery/verify",
                json={"telephone": "0340000015", "code": wrong_code},
            )
            self.assertEqual(rejected.status_code, 429)
            self.assertEqual(
                rejected.json()["detail"]["code"],
                "account_recovery_locked",
            )
            self.assertEqual(
                int(rejected.headers["Retry-After"]),
                main.ACCOUNT_RECOVERY_LOCKOUT_SECONDS,
            )

            valid_after_limit = recovery_client.post(
                "/api/account-recovery/verify",
                json={"telephone": "0340000015", "code": code},
            )
            self.assertEqual(valid_after_limit.status_code, 429)

            request_during_lockout = recovery_client.post(
                "/api/account-recovery/request",
                json={"telephone": "0340000015"},
            )
            self.assertEqual(request_during_lockout.status_code, 429)
        finally:
            recovery_client.close()

    def test_existing_recovery_table_migrates_lockout_column(self):
        with self.engine.begin() as connection:
            connection.exec_driver_sql("DROP TABLE QC_ACCOUNT_RECOVERY_CODE")
            connection.exec_driver_sql(
                "CREATE TABLE QC_ACCOUNT_RECOVERY_CODE ("
                "ID INTEGER PRIMARY KEY, "
                "ID_USER INTEGER NOT NULL, "
                "CODE_HASH VARCHAR(64) NOT NULL, "
                "CODE_SALT VARCHAR(32) NOT NULL, "
                "CODE_DISPLAY VARCHAR(6), "
                "DATE_ISSUED DATETIME NOT NULL, "
                "DATE_EXPIRATION DATETIME NOT NULL, "
                "ATTEMPTS INTEGER NOT NULL DEFAULT 0, "
                "USED_AT DATETIME)"
            )

        main.ensure_account_recovery_schema(self.engine)
        with self.engine.connect() as connection:
            columns = {
                row[1].upper()
                for row in connection.exec_driver_sql(
                    "PRAGMA table_info(QC_ACCOUNT_RECOVERY_CODE)"
                ).fetchall()
            }
        self.assertIn("LOCKOUT_UNTIL", columns)

    def test_simultaneous_registrations_share_the_session_cooldown(self):
        self.client.get("/api/registration/session")
        token = self.client.cookies.get(main.DEVICE_SESSION_COOKIE)
        profiles = [
            {"nom": "Test", "prenoms": "Un", "telephone": "0340000011"},
            {"nom": "Test", "prenoms": "Deux", "telephone": "0340000012"},
        ]

        def register(profile):
            with TestClient(
                main.app,
                cookies={main.DEVICE_SESSION_COOKIE: token},
            ) as client:
                return client.post("/api/users/register", json=profile).status_code

        with ThreadPoolExecutor(max_workers=2) as executor:
            statuses = list(executor.map(register, profiles))

        self.assertEqual(sorted(statuses), [200, 429])

    def test_global_theme_is_persisted_and_admin_only(self):
        initial = self.client.get("/api/theme")
        self.assertEqual(initial.status_code, 200)
        self.assertEqual(initial.json(), {"theme": "light"})

        forbidden = self.client.put("/api/admin/theme", json={"theme": "dark"})
        self.assertEqual(forbidden.status_code, 401)

        headers = {"Authorization": f"Bearer {main.create_admin_token()}"}
        invalid = self.client.put(
            "/api/admin/theme",
            json={"theme": "sunset"},
            headers=headers,
        )
        self.assertEqual(invalid.status_code, 422)

        themes = ["green", "light", "dark", "midnight", "black", "floral"]
        for theme in themes:
            updated = self.client.put(
                "/api/admin/theme",
                json={"theme": theme},
                headers=headers,
            )
            self.assertEqual(updated.status_code, 200)
            self.assertEqual(updated.json(), {"theme": theme})
            self.assertEqual(self.client.get("/api/theme").json(), {"theme": theme})

        with self.session_factory() as db:
            config = db.query(AppConfiguration).one()
            self.assertEqual(config.THEME, "floral")

    def test_theme_schema_migration_preserves_existing_theme(self):
        with self.engine.begin() as connection:
            connection.exec_driver_sql("DROP TABLE QC_APP_CONFIG")
            connection.exec_driver_sql(
                "CREATE TABLE QC_APP_CONFIG ("
                "ID INTEGER PRIMARY KEY CHECK (ID = 1), "
                "THEME VARCHAR(10) NOT NULL "
                "CHECK (THEME IN ('light', 'dark')), "
                "DATE_MODIFICATION DATETIME NOT NULL)"
            )
            connection.exec_driver_sql(
                "INSERT INTO QC_APP_CONFIG (ID, THEME, DATE_MODIFICATION) "
                "VALUES (1, 'dark', '2026-01-01 00:00:00')"
            )

        main.ensure_theme_schema(self.engine)
        with self.session_factory() as db:
            config = db.query(AppConfiguration).one()
            self.assertEqual(config.THEME, "dark")
            config.THEME = "floral"
            db.commit()
            self.assertEqual(
                db.query(AppConfiguration).one().THEME,
                "floral",
            )

    def test_four_photos_are_allowed_and_file_size_limit_is_unchanged(self):
        self.client.get("/api/registration/session")
        registration = self.client.post(
            "/api/users/register",
            json={
                "nom": "Test",
                "prenoms": "Photos",
                "telephone": "0340000020",
            },
        )
        self.assertNotIn("id", registration.json())

        image_buffer = io.BytesIO()
        Image.new("RGB", (2, 2), color="green").save(image_buffer, format="PNG")
        image_data = image_buffer.getvalue()
        for order in range(1, main.MAX_PHOTOS_PER_CONTENT + 1):
            response = self.client.post(
                f"/api/photos/upload?order={order}"
                f"&idempotence_key=test-photo-{order}",
                files={"file": (f"photo-{order}.png", image_data, "image/png")},
            )
            self.assertEqual(response.status_code, 200)

        invalid_position = self.client.post(
            "/api/photos/upload?order=5&idempotence_key=test-photo-5",
            files={"file": ("photo-5.png", image_data, "image/png")},
        )
        self.assertEqual(invalid_position.status_code, 422)

        oversized = self.client.post(
            "/api/photos/upload?order=1"
            "&idempotence_key=oversized-photo",
            files={
                "file": (
                    "large.png",
                    b"x" * (5 * 1024 * 1024 + 1),
                    "image/png",
                )
            },
        )
        self.assertEqual(oversized.status_code, 413)
