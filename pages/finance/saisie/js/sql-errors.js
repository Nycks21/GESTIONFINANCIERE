// sql-errors.js — Traduction des erreurs SQL en messages lisibles
// ⭐ Ne remplace PAS les logs techniques : en console on garde l'original.
'use strict';

window.SqlErrors = window.SqlErrors || {};

(function () {
    // ---------- Dictionnaire des contraintes connues ----------
    const FK_MESSAGES = {
        FK_FLETTRAGE_LIGNE_ECRITURE: {
            title: 'Modification impossible — ligne déjà lettrée',
            body:
                'Cette ligne d\'écriture ne peut pas être modifiée car elle est ' +
                'utilisée dans un <b>lettrage</b> (rapprochement de règlement).<br><br>' +
                '<b>Pour la modifier :</b><br>' +
                '1. Ouvrez le module de <b>lettrage / rapprochement</b><br>' +
                '2. Annulez (délettrez) la ligne concernée<br>' +
                '3. Revenez ici pour modifier la ligne d\'écriture'
        },
        FK_FLETTRAGE_ECRITURE: {
            title: 'Suppression impossible — écriture lettrée',
            body:
                'Cette écriture ne peut pas être supprimée car elle est utilisée dans ' +
                'un <b>lettrage</b>.<br><br>' +
                '<b>Action :</b> annulez d\'abord le lettrage dans le module de rapprochement.'
        }
    };

    const SQL_CODE_MESSAGES = {
        '547': {
            title: 'Suppression impossible',
            body:
                'Cet enregistrement est utilisé par d\'autres données et ne peut pas ' +
                'être supprimé.<br><br>' +
                '<b>Action :</b> vérifiez les dépendances liées avant de réessayer.'
        },
        '2627': { title: 'Doublon détecté', body: 'Un enregistrement identique existe déjà.' },
        '2601': { title: 'Doublon détecté', body: 'Un enregistrement identique existe déjà.' },
        '1205': {
            title: 'Conflit de verrouillage',
            body: 'Un autre utilisateur modifie ces données. Réessayez dans quelques instants.'
        },
        '4060': {
            title: 'Base de données inaccessible',
            body: 'Connexion à la base impossible. Contactez l\'administrateur.'
        }
    };

    // ---------- Helpers de détection ----------
    function _extractSqlCode(text) {
        if (!text) return null;
        const m = String(text).match(/(?:SQL\s*Error\s*)?\b(\d{4,5})\b/i);
        return m ? m[1] : null;
    }

    function _extractConstraintName(text) {
        if (!text) return null;
        // FK_xxx, PK_xxx, UQ_xxx, DF_xxx, CK_xxx
        const m = String(text).match(/\b(FK_[A-Z0-9_]+|PK_[A-Z0-9_]+|UQ_[A-Z0-9_]+)\b/i);
        return m ? m[1].toUpperCase() : null;
    }

    function _extractTableName(text) {
        if (!text) return null;
        const m = String(text).match(/table\s+["']?dbo\.([A-Z0-9_]+)["']?/i);
        return m ? m[1].toUpperCase() : null;
    }

    // ---------- API publique ----------
    window.SqlErrors.translate = function (rawError) {
        const raw = rawError == null ? '' : String(rawError);
        const code = _extractSqlCode(raw);
        const constraint = _extractConstraintName(raw);

        // 1) Contrainte FK connue → message dédié
        if (constraint && FK_MESSAGES[constraint]) {
            return {
                title: FK_MESSAGES[constraint].title,
                message: FK_MESSAGES[constraint].body,
                sqlCode: code,
                constraintName: constraint,
                technicalDetail: raw,
                matched: 'constraint'
            };
        }

        // 2) Code SQL connu
        if (code && SQL_CODE_MESSAGES[code]) {
            return {
                title: SQL_CODE_MESSAGES[code].title,
                message: SQL_CODE_MESSAGES[code].body,
                sqlCode: code,
                constraintName: constraint,
                technicalDetail: raw,
                matched: 'code'
            };
        }

        // 3) Fallback : FK détectée mais pas dans le dico
        if (code === '547' || constraint || /conflit avec la contrainte/i.test(raw)) {
            const table = _extractTableName(raw);
            return {
                title: 'Suppression impossible',
                message:
                    'Cet enregistrement est référencé par d\'autres données' +
                    (table ? ' (table <b>' + table + '</b>)' : '') +
                    ' et ne peut pas être supprimé.<br><br>' +
                    '<b>Action :</b> supprimez d\'abord les dépendances liées.',
                sqlCode: code,
                constraintName: constraint,
                tableName: table,
                technicalDetail: raw,
                matched: 'fallback_fk'
            };
        }

        // 4) Aucun match → on renvoie tel quel (l'appelant garde l'ancien comportement)
        return { title: null, message: raw, technicalDetail: raw, matched: null };
    };

    // Affiche un message lisible + log l'original en console
    window.SqlErrors.show = function (rawError, options) {
        options = options || {};
        const info = window.SqlErrors.translate(rawError);

        // Log technique conservé pour les devs
        if (info.technicalDetail) {
            console.error('[SQL error technical detail]', info.technicalDetail);
        }

        // Si non reconnu → on délègue (l'appelant décidera)
        if (!info.matched) {
            if (typeof options.onUnknown === 'function') {
                return options.onUnknown(rawError);
            }
            return null;
        }

        // Affichage humain
        if (typeof Swal !== 'undefined') {
            return Swal.fire({
                icon: 'error',
                title: info.title,
                html: info.message,
                confirmButtonText: 'J\'ai compris',
                confirmButtonColor: '#2563EB'
            });
        }

        if (typeof showErrorToast === 'function') {
            const plain = info.title + ' — ' + info.message.replace(/<[^>]+>/g, '');
            showErrorToast(plain);
            return null;
        }

        alert(info.title + '\n\n' + info.message.replace(/<[^>]+>/g, ''));
        return null;
    };
})();
