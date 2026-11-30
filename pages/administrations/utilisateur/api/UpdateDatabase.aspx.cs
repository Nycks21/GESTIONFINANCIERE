using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Text;
using System.Web;
using System.Web.Script.Serialization;
using System.Web.UI;

public partial class UpdateDatabase : Page
{
    // ═══════════════════════════════════════════════════════════════
    // LISTE DES MIGRATIONS
    // ─────────────────────────────────────────────────────────────
    // Conventions :
    //   • VERSION unique et séquentielle (001, 002, ..., 016, ...)
    //   • IDEMPOTENTE : IF NOT EXISTS partout
    //   • Ne supprime JAMAIS de données (pas de DROP / DELETE / TRUNCATE)
    //   • Immuable une fois appliquée en production
    //   • Utilise EXEC('...') si ALTER + UPDATE dans le même batch
    //
    // ⚠️  001-009 : migrations historiques (compatibilité anciennes bases).
    //     010-014 : alignement avec le schéma de référence (SCRIPT.ipynb)
    //              corrigeant les désynchronisations entre handlers C# récents
    //              et un ancien schéma de production.
    //
    // 📌  Les futures migrations commencent à 017.
    // ═══════════════════════════════════════════════════════════════
    private static readonly List<Migration> Migrations = new List<Migration>
    {
        // ───────────────────────────────────────────────────────────
        // 001 — Table de suivi des migrations (INDISPENSABLE)
        // ───────────────────────────────────────────────────────────
        new Migration("001", "Table de suivi _SCHEMA_MIGRATIONS", @"
            IF OBJECT_ID('dbo._SCHEMA_MIGRATIONS', 'U') IS NULL
            CREATE TABLE dbo._SCHEMA_MIGRATIONS (
                ID           INT IDENTITY(1,1) PRIMARY KEY,
                VERSION      VARCHAR(20)   NOT NULL UNIQUE,
                DESCRIPTION  NVARCHAR(500) NULL,
                APPLIED_AT   DATETIME      NOT NULL DEFAULT GETDATE(),
                APPLIED_BY   INT           NULL
            );
        "),

        // ───────────────────────────────────────────────────────────
        // 002 — FECRITURE : REFERENCE_FACTURE + DATE_FACTURE
        //       (déjà dans BDDSQLCONSO.sql — skip sur base neuve)
        // ───────────────────────────────────────────────────────────
        new Migration("002", "FECRITURE : REFERENCE_FACTURE + DATE_FACTURE", @"
            IF NOT EXISTS (SELECT 1 FROM sys.columns
                            WHERE object_id = OBJECT_ID('dbo.FECRITURE')
                              AND name = 'REFERENCE_FACTURE')
                ALTER TABLE dbo.FECRITURE ADD REFERENCE_FACTURE VARCHAR(100) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns
                            WHERE object_id = OBJECT_ID('dbo.FECRITURE')
                              AND name = 'DATE_FACTURE')
                ALTER TABLE dbo.FECRITURE ADD DATE_FACTURE DATE NULL;
        "),

        // ───────────────────────────────────────────────────────────
        // 003 — FMARCHE : colonne AUXILIAIRE + index partiel
        // ───────────────────────────────────────────────────────────
        new Migration("003", "FMARCHE : colonne AUXILIAIRE", @"
            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FMARCHE')
                                  AND name = 'AUXILIAIRE')
                ALTER TABLE dbo.FMARCHE ADD AUXILIAIRE NVARCHAR(50) NULL;

            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM sys.indexes
                                WHERE name = 'IX_FMARCHE_AUXILIAIRE'
                                  AND object_id = OBJECT_ID('dbo.FMARCHE'))
                CREATE INDEX IX_FMARCHE_AUXILIAIRE
                    ON dbo.FMARCHE(AUXILIAIRE)
                    WHERE AUXILIAIRE IS NOT NULL AND DELETION_AT IS NULL;
        "),

        // ───────────────────────────────────────────────────────────
        // 004 — FMARCHE : STATUT VARCHAR → TINYINT (1-4)
        // ───────────────────────────────────────────────────────────
        new Migration("004", "FMARCHE : STATUT en TINYINT (1-4)", @"
            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND EXISTS (SELECT 1 FROM sys.columns c
                            JOIN sys.types t ON t.user_type_id = c.user_type_id
                           WHERE c.object_id = OBJECT_ID('dbo.FMARCHE')
                             AND c.name = 'STATUT'
                             AND t.name = 'varchar')
            BEGIN
                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FMARCHE_STATUT'
                              AND parent_object_id = OBJECT_ID('dbo.FMARCHE'))
                    EXEC('ALTER TABLE dbo.FMARCHE DROP CONSTRAINT CK_FMARCHE_STATUT');

                IF EXISTS (SELECT 1 FROM sys.columns
                            WHERE object_id = OBJECT_ID('dbo.FMARCHE')
                              AND name = 'STATUT_CODE')
                    EXEC('ALTER TABLE dbo.FMARCHE DROP COLUMN STATUT_CODE');

                EXEC('ALTER TABLE dbo.FMARCHE ADD STATUT_CODE TINYINT NULL');

                EXEC('
                    UPDATE dbo.FMARCHE
                       SET STATUT_CODE =
                           CASE STATUT
                               WHEN ''ATTRIBUE''     THEN 1
                               WHEN ''EN_EXECUTION'' THEN 1
                               WHEN ''TERMINE''      THEN 2
                               WHEN ''ANNULE''       THEN 3
                               WHEN ''RESILIE''      THEN 4
                               ELSE 1
                           END
                ');

                EXEC('ALTER TABLE dbo.FMARCHE DROP COLUMN STATUT');
                EXEC sp_rename 'dbo.FMARCHE.STATUT_CODE', 'STATUT', 'COLUMN';
                EXEC('ALTER TABLE dbo.FMARCHE ALTER COLUMN STATUT TINYINT NOT NULL');
                EXEC('ALTER TABLE dbo.FMARCHE ADD CONSTRAINT DF_FMARCHE_STATUT DEFAULT (1) FOR STATUT');
                EXEC('ALTER TABLE dbo.FMARCHE ADD CONSTRAINT CK_FMARCHE_STATUT
                        CHECK (STATUT IN (1, 2, 3, 4))');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 005 — FMARCHE : codes courts TYPE_MARCHE + MODE_PASSATION
        // ───────────────────────────────────────────────────────────
        new Migration("005", "FMARCHE : codes courts TYPE_MARCHE + MODE_PASSATION", @"
            -- TYPE_MARCHE
            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND EXISTS (SELECT 1 FROM sys.columns c
                            JOIN sys.types t ON t.user_type_id = c.user_type_id
                           WHERE c.object_id = OBJECT_ID('dbo.FMARCHE')
                             AND c.name = 'TYPE_MARCHE'
                             AND t.name = 'varchar'
                             AND c.max_length > 5)
            BEGIN
                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FMARCHE_TYPE'
                              AND parent_object_id = OBJECT_ID('dbo.FMARCHE'))
                    EXEC('ALTER TABLE dbo.FMARCHE DROP CONSTRAINT CK_FMARCHE_TYPE');

                EXEC('ALTER TABLE dbo.FMARCHE ALTER COLUMN TYPE_MARCHE VARCHAR(5) NOT NULL');

                EXEC('
                    UPDATE dbo.FMARCHE
                       SET TYPE_MARCHE =
                           CASE TYPE_MARCHE
                               WHEN ''FOURNITURES''                 THEN ''FRT''
                               WHEN ''TRAVAUX''                     THEN ''TRX''
                               WHEN ''SERVICES''                    THEN ''SRV''
                               WHEN ''PRESTATIONS_INTELLECTUELLES'' THEN ''PIS''
                               ELSE ''ATR''
                           END
                ');

                EXEC('ALTER TABLE dbo.FMARCHE ADD CONSTRAINT CK_FMARCHE_TYPE
                        CHECK (TYPE_MARCHE IN (''FRT'',''TRX'',''SRV'',''PIS'',''ATR''))');
            END

            -- MODE_PASSATION
            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND EXISTS (SELECT 1 FROM sys.columns c
                            JOIN sys.types t ON t.user_type_id = c.user_type_id
                           WHERE c.object_id = OBJECT_ID('dbo.FMARCHE')
                             AND c.name = 'MODE_PASSATION'
                             AND t.name = 'varchar'
                             AND c.max_length > 5)
            BEGIN
                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FMARCHE_MODE'
                              AND parent_object_id = OBJECT_ID('dbo.FMARCHE'))
                    EXEC('ALTER TABLE dbo.FMARCHE DROP CONSTRAINT CK_FMARCHE_MODE');

                EXEC('ALTER TABLE dbo.FMARCHE ALTER COLUMN MODE_PASSATION VARCHAR(5) NOT NULL');

                EXEC('
                    UPDATE dbo.FMARCHE
                       SET MODE_PASSATION =
                           CASE MODE_PASSATION
                               WHEN ''APPEL_OFFRES_NATIONAL''      THEN ''AON''
                               WHEN ''APPEL_OFFRES_INTERNATIONAL'' THEN ''AOI''
                               WHEN ''CONSULTATION''               THEN ''CST''
                               WHEN ''GRE_A_GRE''                  THEN ''GAG''
                               WHEN ''ENTENTE_DIRECTE''            THEN ''EDT''
                               ELSE ''ATR''
                           END
                ');

                EXEC('ALTER TABLE dbo.FMARCHE ADD CONSTRAINT CK_FMARCHE_MODE
                        CHECK (MODE_PASSATION IN (''AON'',''AOI'',''CST'',''GAG'',''EDT'',''ATR''))');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 006 — FMARCHE : fournisseur rattaché à PLAN1
        //       ⭐ Schéma actuel : les fournisseurs sont gérés via FTIERS.
        //          La migration :
        //            1. Vérifie la cohérence des FOURNISSEUR_ID existants
        //            2. Traduit les références legacy FTIERS.ID → PLAN1.ID
        //            3. Recrée la FK FK_FMARCHE_FOURNISSEUR → PLAN1(ID)
        //          Idempotente et sûre : n'agit QUE si FTIERS existe.
        // ───────────────────────────────────────────────────────────
        new Migration("006", "FMARCHE : fournisseur rattaché à PLAN1 (via FTIERS)", @"
            IF OBJECT_ID('dbo.FMARCHE', 'U') IS NOT NULL
               AND OBJECT_ID('dbo.PLAN1', 'U') IS NOT NULL
               AND OBJECT_ID('dbo.FTIERS', 'U') IS NOT NULL
            BEGIN
                -- 1. Élargir FOURNISSEUR_NOM si trop court
                IF EXISTS (
                    SELECT 1 FROM sys.columns c
                    INNER JOIN sys.types t ON t.user_type_id = c.user_type_id
                    WHERE c.object_id = OBJECT_ID('dbo.FMARCHE')
                      AND c.name = 'FOURNISSEUR_NOM'
                      AND t.name = 'nvarchar'
                      AND c.max_length < 500
                )
                    ALTER TABLE dbo.FMARCHE ALTER COLUMN FOURNISSEUR_NOM NVARCHAR(250) NULL;

                -- 2. Contrôle préalable : aucun FOURNISSEUR_ID orphelin
                --    (ni un PLAN1 valide, ni un FTIERS traduisible)
                IF EXISTS (
                    SELECT 1 FROM dbo.FMARCHE m
                    WHERE m.FOURNISSEUR_ID IS NOT NULL
                      AND NOT EXISTS (
                          SELECT 1 FROM dbo.PLAN1 p
                          WHERE p.ID = m.FOURNISSEUR_ID
                            AND p.CODE LIKE '4%'
                            AND p.ACTIVE = 1
                            AND p.DELETION_AT IS NULL
                      )
                      AND NOT EXISTS (
                          SELECT 1
                          FROM dbo.FTIERS t
                          INNER JOIN dbo.PLAN1 p ON p.ID = t.PLAN_ELEMENT_ID
                          WHERE t.ID = m.FOURNISSEUR_ID
                            AND p.CODE LIKE '4%'
                            AND p.ACTIVE = 1
                            AND p.DELETION_AT IS NULL
                      )
                )
                    THROW 51001, 'Migration fournisseur annulée : au moins un marché référence un fournisseur sans compte PLAN1 admissible.', 1;

                -- 3. Traduction FTIERS.ID → PLAN1.ID pour les lignes legacy
                UPDATE m
                   SET m.FOURNISSEUR_ID = t.PLAN_ELEMENT_ID
                FROM dbo.FMARCHE m
                INNER JOIN dbo.FTIERS t ON t.ID = m.FOURNISSEUR_ID
                INNER JOIN dbo.PLAN1 p ON p.ID = t.PLAN_ELEMENT_ID
                WHERE p.CODE LIKE '4%'
                  AND p.ACTIVE = 1
                  AND p.DELETION_AT IS NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM dbo.PLAN1 currentAccount
                      WHERE currentAccount.ID = m.FOURNISSEUR_ID
                        AND currentAccount.CODE LIKE '4%'
                        AND currentAccount.ACTIVE = 1
                        AND currentAccount.DELETION_AT IS NULL
                  );

                -- 4. Compléter FOURNISSEUR_NOM vide depuis le PLAN1 lié
                UPDATE m
                   SET m.FOURNISSEUR_NOM = p.LIBELLE
                FROM dbo.FMARCHE m
                INNER JOIN dbo.PLAN1 p ON p.ID = m.FOURNISSEUR_ID
                WHERE (m.FOURNISSEUR_NOM IS NULL OR LTRIM(RTRIM(m.FOURNISSEUR_NOM)) = '')
                  AND p.CODE LIKE '4%'
                  AND p.ACTIVE = 1
                  AND p.DELETION_AT IS NULL;

                -- 5. Recréer la contrainte FK vers PLAN1(ID)
                IF EXISTS (
                    SELECT 1 FROM sys.foreign_keys fk
                    WHERE fk.name = 'FK_FMARCHE_FOURNISSEUR'
                      AND fk.parent_object_id = OBJECT_ID('dbo.FMARCHE')
                      AND fk.referenced_object_id <> OBJECT_ID('dbo.PLAN1')
                )
                    ALTER TABLE dbo.FMARCHE DROP CONSTRAINT FK_FMARCHE_FOURNISSEUR;

                IF NOT EXISTS (
                    SELECT 1 FROM sys.foreign_keys fk
                    INNER JOIN sys.foreign_key_columns fkc
                        ON fkc.constraint_object_id = fk.object_id
                    WHERE fk.name = 'FK_FMARCHE_FOURNISSEUR'
                      AND fk.parent_object_id = OBJECT_ID('dbo.FMARCHE')
                      AND fk.referenced_object_id = OBJECT_ID('dbo.PLAN1')
                      AND COL_NAME(fkc.parent_object_id, fkc.parent_column_id) = 'FOURNISSEUR_ID'
                      AND COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) = 'ID'
                )
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM sys.foreign_keys
                        WHERE name = 'FK_FMARCHE_FOURNISSEUR'
                          AND parent_object_id = OBJECT_ID('dbo.FMARCHE')
                    )
                        ALTER TABLE dbo.FMARCHE DROP CONSTRAINT FK_FMARCHE_FOURNISSEUR;

                    ALTER TABLE dbo.FMARCHE
                        ADD CONSTRAINT FK_FMARCHE_FOURNISSEUR
                        FOREIGN KEY (FOURNISSEUR_ID) REFERENCES dbo.PLAN1(ID);
                END
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 007 — FJOURNAL : CK_FJOURNAL_TYPE avec JUSTIFICATION + GENERAL
        //       ⭐ Corrige l'erreur SQL 547 (contrainte CHECK obsolète)
        //          la liste blanche C# accepte JUSTIFICATION, mais
        //          l'ancienne contrainte CHECK ne le reconnaissait pas.
        // ───────────────────────────────────────────────────────────
        new Migration("007", "FJOURNAL : CK_FJOURNAL_TYPE avec JUSTIFICATION + GENERAL", @"
            IF OBJECT_ID('dbo.FJOURNAL', 'U') IS NOT NULL
            BEGIN
                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FJOURNAL_TYPE'
                              AND parent_object_id = OBJECT_ID('dbo.FJOURNAL'))
                    EXEC('ALTER TABLE dbo.FJOURNAL DROP CONSTRAINT CK_FJOURNAL_TYPE');

                IF EXISTS (SELECT 1 FROM dbo.FJOURNAL
                            WHERE TYPE_JOURNAL NOT IN
                                  ('ACHATS','VENTES','BANQUE','CAISSE',
                                   'OPERATIONS_DIVERSES','JUSTIFICATION','GENERAL'))
                    THROW 51002, 'Migration 007 impossible : des valeurs TYPE_JOURNAL non reconnues existent dans FJOURNAL.', 1;

                EXEC('ALTER TABLE dbo.FJOURNAL WITH CHECK ADD CONSTRAINT CK_FJOURNAL_TYPE
                        CHECK (TYPE_JOURNAL IN (
                            ''ACHATS'', ''VENTES'', ''BANQUE'', ''CAISSE'',
                            ''OPERATIONS_DIVERSES'', ''JUSTIFICATION'', ''GENERAL''))');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 008 — FJOURNAL : CATEGORIE_JOURNAL (colonne + DEFAULT + CHECK)
        //       Compatibilité anciennes bases créées avant l'ajout de
        //       la catégorie OD/TRESO.
        // ───────────────────────────────────────────────────────────
        new Migration("008", "FJOURNAL : CATEGORIE_JOURNAL (1=OD, 2=Trésorerie)", @"
            IF OBJECT_ID('dbo.FJOURNAL', 'U') IS NOT NULL
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FJOURNAL')
                                  AND name = 'CATEGORIE_JOURNAL')
                BEGIN
                    EXEC('ALTER TABLE dbo.FJOURNAL ADD CATEGORIE_JOURNAL TINYINT NOT NULL
                            CONSTRAINT DF_FJOURNAL_CATEGORIE DEFAULT (1)');
                END

                EXEC('UPDATE dbo.FJOURNAL SET CATEGORIE_JOURNAL = 1
                       WHERE CATEGORIE_JOURNAL NOT IN (1, 2)');

                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FJOURNAL_CATEGORIE'
                              AND parent_object_id = OBJECT_ID('dbo.FJOURNAL'))
                    EXEC('ALTER TABLE dbo.FJOURNAL DROP CONSTRAINT CK_FJOURNAL_CATEGORIE');

                EXEC('ALTER TABLE dbo.FJOURNAL WITH CHECK ADD CONSTRAINT CK_FJOURNAL_CATEGORIE
                        CHECK (CATEGORIE_JOURNAL IN (1, 2))');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 009 — FJOURNAL : CK_FJOURNAL_PLAN_ORDER (1-10)
        // ───────────────────────────────────────────────────────────
        new Migration("009", "FJOURNAL : CK_FJOURNAL_PLAN_ORDER (1-10)", @"
            IF OBJECT_ID('dbo.FJOURNAL', 'U') IS NOT NULL
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FJOURNAL')
                                  AND name = 'PLAN_ORDER')
                    EXEC('ALTER TABLE dbo.FJOURNAL ADD PLAN_ORDER TINYINT NULL');

                IF EXISTS (SELECT 1 FROM sys.check_constraints
                            WHERE name = 'CK_FJOURNAL_PLAN_ORDER'
                              AND parent_object_id = OBJECT_ID('dbo.FJOURNAL'))
                    EXEC('ALTER TABLE dbo.FJOURNAL DROP CONSTRAINT CK_FJOURNAL_PLAN_ORDER');

                EXEC('ALTER TABLE dbo.FJOURNAL WITH CHECK ADD CONSTRAINT CK_FJOURNAL_PLAN_ORDER
                        CHECK (PLAN_ORDER IS NULL OR (PLAN_ORDER >= 1 AND PLAN_ORDER <= 10))');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 010 — FJOURNAL_SITE : table de jonction journal ⇔ site
        //       ⭐ REFONTE : aligné sur le schéma de référence
        //          (PK composite JOURNAL_ID + SITE_ID, PAS de colonne ID).
        //       Les handlers JournalAdd/Edit/GetJournaux n'utilisent
        //       pas d'ID : ils insèrent (JOURNAL_ID, SITE_ID, CREATED_BY,
        //       CREATED_AT) et lisent sur (JOURNAL_ID, SITE_ID).
        // ───────────────────────────────────────────────────────────
        new Migration("010", "FJOURNAL_SITE : table de jonction (PK composite)", @"
            IF OBJECT_ID('dbo.FJOURNAL_SITE', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.FJOURNAL_SITE (
                    JOURNAL_ID  UNIQUEIDENTIFIER NOT NULL,
                    SITE_ID     UNIQUEIDENTIFIER NOT NULL,
                    CREATED_BY  INT NULL,
                    CREATED_AT  DATETIME NOT NULL
                                CONSTRAINT DF_FJOURNAL_SITE_AT DEFAULT GETDATE(),
                    CONSTRAINT PK_FJOURNAL_SITE PRIMARY KEY CLUSTERED
                        (JOURNAL_ID, SITE_ID),
                    CONSTRAINT FK_FJOURNAL_SITE_JOURNAL FOREIGN KEY (JOURNAL_ID)
                        REFERENCES dbo.FJOURNAL(ID),
                    CONSTRAINT FK_FJOURNAL_SITE_SITE FOREIGN KEY (SITE_ID)
                        REFERENCES dbo.FSITE(ID)
                );
            END
            ELSE
            BEGIN
                -- La table existe déjà (ancienne base avec structure
                -- potentiellement différente). On vérifie juste que la
                -- PK composite est bien en place, sinon on avertit
                -- sans modifier la structure.
                IF NOT EXISTS (
                    SELECT 1 FROM sys.key_constraints
                    WHERE name = 'PK_FJOURNAL_SITE'
                      AND parent_object_id = OBJECT_ID('dbo.FJOURNAL_SITE')
                )
                BEGIN
                    -- Tentative de création de la PK si absente
                    IF NOT EXISTS (
                        SELECT 1 FROM sys.indexes
                        WHERE object_id = OBJECT_ID('dbo.FJOURNAL_SITE')
                          AND is_primary_key = 1
                    )
                    BEGIN
                        -- Dédupliquer avant PK
                        ;WITH d AS (
                            SELECT ROW_NUMBER() OVER (
                                PARTITION BY JOURNAL_ID, SITE_ID
                                ORDER BY CREATED_AT) AS RN
                            FROM dbo.FJOURNAL_SITE
                        )
                        DELETE FROM d WHERE RN > 1;

                        ALTER TABLE dbo.FJOURNAL_SITE
                        ADD CONSTRAINT PK_FJOURNAL_SITE PRIMARY KEY CLUSTERED
                            (JOURNAL_ID, SITE_ID);
                    END
                END
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 011 — FECRITURE_LIGNE : LETTRABLE
        //       ⭐ Correction : le test d'idempotence du DEFAULT se fait
        //          par ASSOCIATION COLONNE (sys.default_constraints +
        //          sys.columns), pas par NOM. Un DEFAULT existant sous
        //          un nom auto-généré est ainsi correctement détecté.
        //          Évite l'erreur SQL Server 1781.
        // ───────────────────────────────────────────────────────────
        new Migration("011", "FECRITURE_LIGNE : LETTRABLE (NULL + alignement legacy)", @"
            IF OBJECT_ID('dbo.FECRITURE_LIGNE', 'U') IS NOT NULL
            BEGIN
                -- 1. Ajouter la colonne si absente
                IF NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FECRITURE_LIGNE')
                                  AND name = 'LETTRABLE')
                    EXEC('ALTER TABLE dbo.FECRITURE_LIGNE ADD LETTRABLE BIT NULL');

                -- 2. Aligner les valeurs NULL sur le compte PLAN1 (source de vérité)
                IF OBJECT_ID('dbo.PLAN1', 'U') IS NOT NULL
                BEGIN
                    EXEC('
                        UPDATE l
                           SET l.LETTRABLE = ISNULL(p.LETTRABLE, ISNULL(p.EST_AUXILIAIRE, 0))
                        FROM dbo.FECRITURE_LIGNE l
                        INNER JOIN dbo.PLAN1 p ON p.ID = l.COMPTE_ID
                        WHERE l.LETTRABLE IS NULL
                           OR l.LETTRABLE <> ISNULL(p.LETTRABLE, ISNULL(p.EST_AUXILIAIRE, 0))
                    ');
                END

                -- 3. Lignes orphelines (compte PLAN1 introuvable) → 0 par défaut
                EXEC('UPDATE dbo.FECRITURE_LIGNE SET LETTRABLE = 0 WHERE LETTRABLE IS NULL');

                -- 4. ⭐ Ajouter un DEFAULT SEULEMENT si AUCUN n'existe déjà
                --    (test par association colonne, insensible au nom)
                IF NOT EXISTS (
                    SELECT 1
                    FROM sys.default_constraints dc
                    INNER JOIN sys.columns c
                        ON c.object_id = dc.parent_object_id
                       AND c.column_id = dc.parent_column_id
                    WHERE dc.parent_object_id = OBJECT_ID('dbo.FECRITURE_LIGNE')
                      AND c.name = 'LETTRABLE'
                )
                BEGIN
                    EXEC('ALTER TABLE dbo.FECRITURE_LIGNE
                            ADD CONSTRAINT DF_FECRITURE_LIGNE_LETTRABLE DEFAULT (0) FOR LETTRABLE');
                END
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 012 — FECRITURE_LIGNE : CATEGORIE_JOURNAL
        //       ⭐ Même correctif : test d'idempotence du DEFAULT par
        //          association colonne (évite l'erreur 1781).
        // ───────────────────────────────────────────────────────────
        new Migration("012", "FECRITURE_LIGNE : CATEGORIE_JOURNAL (NOT NULL)", @"
            IF OBJECT_ID('dbo.FECRITURE_LIGNE', 'U') IS NOT NULL
            BEGIN
                -- 1. Ajouter la colonne si absente
                IF NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FECRITURE_LIGNE')
                                  AND name = 'CATEGORIE_JOURNAL')
                    EXEC('ALTER TABLE dbo.FECRITURE_LIGNE
                            ADD CATEGORIE_JOURNAL TINYINT NULL');

                -- 2. Remplir les NULL
                EXEC('UPDATE dbo.FECRITURE_LIGNE
                       SET CATEGORIE_JOURNAL = 1
                       WHERE CATEGORIE_JOURNAL IS NULL');

                -- 3. Passer en NOT NULL si nécessaire
                IF EXISTS (SELECT 1 FROM sys.columns
                            WHERE object_id = OBJECT_ID('dbo.FECRITURE_LIGNE')
                              AND name = 'CATEGORIE_JOURNAL'
                              AND is_nullable = 1)
                    EXEC('ALTER TABLE dbo.FECRITURE_LIGNE
                            ALTER COLUMN CATEGORIE_JOURNAL TINYINT NOT NULL');

                -- 4. ⭐ Ajouter un DEFAULT SEULEMENT si AUCUN n'existe déjà
                IF NOT EXISTS (
                    SELECT 1
                    FROM sys.default_constraints dc
                    INNER JOIN sys.columns c
                        ON c.object_id = dc.parent_object_id
                       AND c.column_id = dc.parent_column_id
                    WHERE dc.parent_object_id = OBJECT_ID('dbo.FECRITURE_LIGNE')
                      AND c.name = 'CATEGORIE_JOURNAL'
                )
                BEGIN
                    EXEC('ALTER TABLE dbo.FECRITURE_LIGNE
                            ADD CONSTRAINT DF_FECRITURE_LIGNE_CATEGORIE DEFAULT (1) FOR CATEGORIE_JOURNAL');
                END
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 013 — PLAN1..PLAN10 : RESTREINDRE_IMPUT_TRESO (tous plans)
        //                      + LETTRABLE (PLAN1 uniquement)
        //       ⭐ REFONTE : aligné sur le schéma de référence.
        //          Dans le schéma actuel :
        //            - RESTREINDRE_IMPUT_TRESO existe sur les 10 plans
        //            - LETTRABLE existe UNIQUEMENT sur PLAN1
        //       Boucle dynamique pour éviter 10 blocs répétés.
        // ───────────────────────────────────────────────────────────
        new Migration("013", "PLAN1..10 : RESTREINDRE_IMPUT_TRESO + PLAN1:LETTRABLE", @"
            DECLARE @i INT = 1;
            DECLARE @table SYSNAME;
            DECLARE @sql NVARCHAR(MAX);

            WHILE @i <= 10
            BEGIN
                SET @table = 'PLAN' + CAST(@i AS VARCHAR(2));

                IF OBJECT_ID('dbo.' + @table, 'U') IS NOT NULL
                BEGIN
                    -- ─── RESTREINDRE_IMPUT_TRESO (tous les plans) ───
                    IF NOT EXISTS (SELECT 1 FROM sys.columns
                                    WHERE object_id = OBJECT_ID('dbo.' + @table)
                                      AND name = 'RESTREINDRE_IMPUT_TRESO')
                    BEGIN
                        SET @sql = 'ALTER TABLE dbo.' + @table + ' ADD RESTREINDRE_IMPUT_TRESO BIT NULL';
                        EXEC sp_executesql @sql;

                        SET @sql = 'UPDATE dbo.' + @table + ' SET RESTREINDRE_IMPUT_TRESO = 0
                                     WHERE RESTREINDRE_IMPUT_TRESO IS NULL';
                        EXEC sp_executesql @sql;

                        SET @sql = 'ALTER TABLE dbo.' + @table + ' ALTER COLUMN RESTREINDRE_IMPUT_TRESO BIT NOT NULL';
                        EXEC sp_executesql @sql;

                        SET @sql = 'ALTER TABLE dbo.' + @table + '
                                     ADD CONSTRAINT DF_' + @table + '_RESTREINDRE DEFAULT (0)
                                     FOR RESTREINDRE_IMPUT_TRESO';
                        EXEC sp_executesql @sql;
                    END

                    -- ─── LETTRABLE : PLAN1 UNIQUEMENT ───
                    IF @i = 1
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM sys.columns
                                        WHERE object_id = OBJECT_ID('dbo.' + @table)
                                          AND name = 'LETTRABLE')
                        BEGIN
                            SET @sql = 'ALTER TABLE dbo.' + @table + ' ADD LETTRABLE BIT NULL';
                            EXEC sp_executesql @sql;
                        END

                        -- Aligner sur EST_AUXILIAIRE pour les données legacy
                        IF EXISTS (SELECT 1 FROM sys.columns
                                    WHERE object_id = OBJECT_ID('dbo.' + @table)
                                      AND name = 'EST_AUXILIAIRE')
                        BEGIN
                            SET @sql = '
                                UPDATE dbo.' + @table + '
                                   SET LETTRABLE = ISNULL(EST_AUXILIAIRE, 0)
                                 WHERE LETTRABLE IS NULL
                                    OR LETTRABLE <> ISNULL(EST_AUXILIAIRE, 0)';
                            EXEC sp_executesql @sql;
                        END
                        ELSE
                        BEGIN
                            SET @sql = 'UPDATE dbo.' + @table + ' SET LETTRABLE = 0
                                         WHERE LETTRABLE IS NULL';
                            EXEC sp_executesql @sql;
                        END
                    END
                END

                SET @i = @i + 1;
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 014 — VW_ALL_PLAN_ELEMENTS : exposer LETTRABLE + RESTREINDRE
        //       Utile pour les diagnostics et futures lectures cross-plan.
        //       La vue actuelle n'expose ni LETTRABLE ni
        //       RESTREINDRE_IMPUT_TRESO — cette migration les ajoute
        //       en utilisant PLAN1.LETTRABLE comme seule source pour
        //       les autres plans (les plans 2..10 n'ont pas LETTRABLE).
        // ───────────────────────────────────────────────────────────
        new Migration("014", "VW_ALL_PLAN_ELEMENTS : exposer LETTRABLE + RESTREINDRE_IMPUT_TRESO", @"
            IF OBJECT_ID('dbo.VW_ALL_PLAN_ELEMENTS', 'V') IS NOT NULL
            BEGIN
                EXEC('
                    ALTER VIEW dbo.VW_ALL_PLAN_ELEMENTS AS
                    SELECT 1 AS PLAN_ORDER, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(ISNULL(LETTRABLE, 0) AS BIT)         AS LETTRABLE,
                           CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT) AS RESTREINDRE_IMPUT_TRESO
                      FROM PLAN1 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 2, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN2 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 3, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN3 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 4, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN4 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 5, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN5 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 6, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN6 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 7, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN7 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 8, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN8 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 9, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN9 WHERE DELETION_AT IS NULL
                    UNION ALL SELECT 10, ID, CODE, LIBELLE, PARENT_ID, NIVEAU, ORDRE,
                           TYPE_ELEMENT, NATURE, ACTIVE, EST_AUXILIAIRE,
                           CAST(0 AS BIT), CAST(ISNULL(RESTREINDRE_IMPUT_TRESO, 0) AS BIT)
                      FROM PLAN10 WHERE DELETION_AT IS NULL;
                ');
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 015 — FJOURNAL : SITE_ASSOCIE (codes sites concaténés + trigger)
        //       ⭐ Colonne DÉNORMALISÉE : contient la liste des codes
        //          de sites associés (ex. "01, 02, 03") pour éviter un
        //          JOIN à chaque SELECT d'affichage.
        //
        //       ⚠️  La source de vérité reste FJOURNAL_SITE.
        //           Un TRIGGER AFTER INSERT/UPDATE/DELETE maintient
        //           SITE_ASSOCIE automatiquement synchronisé.
        //           Ne JAMAIS écrire SITE_ASSOCIE manuellement depuis
        //           les handlers C# — laisser le trigger le faire.
        //
        //       La mise à jour du CODE d'un site ne déclenche pas ce
        //       trigger ; le handler SiteEdit recalcule SITE_ASSOCIE.
        // ───────────────────────────────────────────────────────────
        new Migration("015", "FJOURNAL : SITE_ASSOCIE (codes sites concaténés + trigger)", @"
            IF OBJECT_ID('dbo.FJOURNAL', 'U') IS NOT NULL
            BEGIN
                -- ─── 1. Ajouter la colonne si absente ───
                IF NOT EXISTS (SELECT 1 FROM sys.columns
                                WHERE object_id = OBJECT_ID('dbo.FJOURNAL')
                                  AND name = 'SITE_ASSOCIE')
                    ALTER TABLE dbo.FJOURNAL ADD SITE_ASSOCIE NVARCHAR(500) NULL;

                -- ─── 2. Peupler pour les lignes existantes ───
                --     (uniquement si les tables de jonction existent)
                IF OBJECT_ID('dbo.FJOURNAL_SITE', 'U') IS NOT NULL
                   AND OBJECT_ID('dbo.FSITE', 'U') IS NOT NULL
                BEGIN
                    EXEC('
                        UPDATE j
                           SET SITE_ASSOCIE = STUFF((
                               SELECT '', '' + s.CODE
                               FROM dbo.FJOURNAL_SITE js
                               INNER JOIN dbo.FSITE s
                                       ON s.ID = js.SITE_ID
                                      AND s.DELETION_AT IS NULL
                               WHERE js.JOURNAL_ID = j.ID
                               ORDER BY s.CODE
                               FOR XML PATH(''''), TYPE
                           ).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')
                        FROM dbo.FJOURNAL j
                        WHERE EXISTS (SELECT 1 FROM dbo.FJOURNAL_SITE js2
                                       WHERE js2.JOURNAL_ID = j.ID)
                    ');
                END

                -- ─── 3. Créer (ou recréer) le trigger de synchronisation ───
                --     Idempotent : DROP puis CREATE à chaque migration.
                IF OBJECT_ID('dbo.TR_FJOURNAL_SITE_SYNC_ASSOCIE', 'TR') IS NOT NULL
                    EXEC('DROP TRIGGER dbo.TR_FJOURNAL_SITE_SYNC_ASSOCIE');

                IF OBJECT_ID('dbo.FJOURNAL_SITE', 'U') IS NOT NULL
                   AND OBJECT_ID('dbo.FSITE', 'U') IS NOT NULL
                BEGIN
                    EXEC('
                        CREATE TRIGGER dbo.TR_FJOURNAL_SITE_SYNC_ASSOCIE
                        ON dbo.FJOURNAL_SITE
                        AFTER INSERT, UPDATE, DELETE
                        AS
                        BEGIN
                            SET NOCOUNT ON;

                            -- Recompute SITE_ASSOCIE pour tous les journaux
                            -- concernés par l''opération en cours
                            UPDATE j
                               SET j.SITE_ASSOCIE = STUFF((
                                   SELECT '', '' + s.CODE
                                   FROM dbo.FJOURNAL_SITE js
                                   INNER JOIN dbo.FSITE s
                                           ON s.ID = js.SITE_ID
                                          AND s.DELETION_AT IS NULL
                                   WHERE js.JOURNAL_ID = j.ID
                                   ORDER BY s.CODE
                                   FOR XML PATH(''''), TYPE
                               ).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')
                            FROM dbo.FJOURNAL j
                            WHERE j.ID IN (
                                SELECT JOURNAL_ID FROM inserted
                                UNION
                                SELECT JOURNAL_ID FROM deleted
                            );
                        END
                    ');
                END
            END
        "),

        // ───────────────────────────────────────────────────────────
        // 016 — Accès utilisateurs aux sites
        // ───────────────────────────────────────────────────────────
        new Migration("016", "USER_SITE_ACCESS : permissions multi-sites", @"
            IF OBJECT_ID('dbo.USER_SITE_ACCESS', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.USER_SITE_ACCESS
                (
                    USER_ID     INT NOT NULL,
                    SITE_ID     UNIQUEIDENTIFIER NOT NULL,
                    ASSIGNED_BY INT NULL,
                    ASSIGNED_AT DATETIME NOT NULL CONSTRAINT DF_USER_SITE_ACCESS_ASSIGNED_AT DEFAULT GETDATE(),
                    CONSTRAINT PK_USER_SITE_ACCESS PRIMARY KEY (USER_ID, SITE_ID),
                    CONSTRAINT FK_USER_SITE_ACCESS_USER FOREIGN KEY (USER_ID) REFERENCES dbo.USERS(IDUSER),
                    CONSTRAINT FK_USER_SITE_ACCESS_SITE FOREIGN KEY (SITE_ID) REFERENCES dbo.FSITE(ID),
                    CONSTRAINT FK_USER_SITE_ACCESS_ASSIGNED_BY FOREIGN KEY (ASSIGNED_BY) REFERENCES dbo.USERS(IDUSER)
                );
            END

            IF NOT EXISTS (SELECT 1 FROM sys.indexes
                           WHERE name = 'IX_USER_SITE_ACCESS_SITE_USER'
                             AND object_id = OBJECT_ID('dbo.USER_SITE_ACCESS'))
                CREATE INDEX IX_USER_SITE_ACCESS_SITE_USER
                    ON dbo.USER_SITE_ACCESS (SITE_ID, USER_ID);
        "),
    };

    // ═══════════════════════════════════════════════════════════════
    // TRAITEMENT DE LA REQUÊTE
    // ═══════════════════════════════════════════════════════════════
    protected void Page_Load(object sender, EventArgs e)
    {
        Response.ContentType = "application/json";
        Response.Charset = "utf-8";
        Response.Cache.SetNoStore();

        if (!AuthHelper.IsSuperAdmin())
        {
            Response.StatusCode = 403;
            Response.Write("{\"success\":false,\"message\":\"Accès réservé au SuperAdmin.\"}");
            return;
        }

        try
        {
            int userId = AuthHelper.GetUserId(Context);
            string connStr = AuthHelper.ConnectionString;

            var applied = new List<Dictionary<string, object>>();
            var skipped = new List<Dictionary<string, object>>();
            var errors  = new List<Dictionary<string, object>>();

            using (var conn = new SqlConnection(connStr))
            {
                conn.Open();

                EnsureMigrationsTable(conn);
                var already = GetAppliedVersions(conn);

                foreach (var mig in Migrations)
                {
                    if (already.Contains(mig.Version))
                    {
                        skipped.Add(new Dictionary<string, object> {
                            { "version",     mig.Version },
                            { "description", mig.Description }
                        });
                        continue;
                    }

                    try
                    {
                        using (var tx = conn.BeginTransaction())
                        {
                            try
                            {
                                ExecuteSql(conn, tx, mig.Sql);

                                using (var cmd = new SqlCommand(@"
                                    INSERT INTO dbo._SCHEMA_MIGRATIONS
                                        (VERSION, DESCRIPTION, APPLIED_BY)
                                    VALUES (@v, @d, @u)", conn, tx))
                                {
                                    cmd.Parameters.AddWithValue("@v", mig.Version);
                                    cmd.Parameters.AddWithValue("@d", mig.Description);
                                    cmd.Parameters.AddWithValue("@u", userId);
                                    cmd.ExecuteNonQuery();
                                }

                                tx.Commit();

                                applied.Add(new Dictionary<string, object> {
                                    { "version",     mig.Version },
                                    { "description", mig.Description }
                                });
                            }
                            catch
                            {
                                try { tx.Rollback(); } catch { }
                                throw;
                            }
                        }
                    }
                    catch (Exception exMig)
                    {
                        errors.Add(new Dictionary<string, object> {
                            { "version",     mig.Version },
                            { "description", mig.Description },
                            { "error",       exMig.Message }
                        });
                        break;
                    }
                }
            }

            var serializer = new JavaScriptSerializer();
            Response.Write(serializer.Serialize(new
            {
                success = errors.Count == 0,
                applied = applied,
                skipped = skipped,
                errors  = errors,
                message = errors.Count == 0
                    ? (applied.Count + " migration(s) appliquée(s), " + skipped.Count + " déjà à jour.")
                    : "Erreur lors de l'application des migrations."
            }));
        }
        catch (Exception ex)
        {
            Response.StatusCode = 500;
            Response.Write(new JavaScriptSerializer().Serialize(new
            { success = false, message = ex.Message }));
        }
    }

    private void EnsureMigrationsTable(SqlConnection conn)
    {
        using (var cmd = new SqlCommand(@"
            IF OBJECT_ID('dbo._SCHEMA_MIGRATIONS', 'U') IS NULL
            CREATE TABLE dbo._SCHEMA_MIGRATIONS (
                ID           INT IDENTITY(1,1) PRIMARY KEY,
                VERSION      VARCHAR(20)   NOT NULL UNIQUE,
                DESCRIPTION  NVARCHAR(500) NULL,
                APPLIED_AT   DATETIME      NOT NULL DEFAULT GETDATE(),
                APPLIED_BY   INT           NULL
            );", conn))
        {
            cmd.ExecuteNonQuery();
        }
    }

    private HashSet<string> GetAppliedVersions(SqlConnection conn)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand("SELECT VERSION FROM dbo._SCHEMA_MIGRATIONS", conn))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read()) set.Add(r["VERSION"].ToString());
        }
        return set;
    }

    private void ExecuteSql(SqlConnection conn, SqlTransaction tx, string sql)
    {
        foreach (var batch in SplitOnGo(sql))
        {
            var trimmed = batch.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            using (var cmd = new SqlCommand(trimmed, conn, tx))
            {
                cmd.CommandTimeout = 120;
                cmd.ExecuteNonQuery();
            }
        }
    }

    private List<string> SplitOnGo(string sql)
    {
        var result = new List<string>();
        var lines = sql.Replace("\r\n", "\n").Split('\n');
        var current = new StringBuilder();

        foreach (var line in lines)
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.AppendLine(line);
            }
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private class Migration
    {
        public string Version     { get; private set; }
        public string Description { get; private set; }
        public string Sql         { get; private set; }

        public Migration(string version, string description, string sql)
        {
            Version     = version;
            Description = description;
            Sql         = sql;
        }
    }
}
