// ui.js — Helpers UI pour la page Lettrage
// ⭐ Calcule l'état vide à afficher selon le contexte (filtres, statut, lettrage).
// ⭐ Fournit aussi un wrapper d'erreur qui réutilise SqlErrors si disponible.
'use strict';

window.LettrageUI = window.LettrageUI || {};

(function () {

    /**
     * Calcule l'état vide à afficher dans le tableau.
     * @param {Object} opts
     * @param {boolean} opts.hasFilters           - Vrai si un compte est sélectionné
     * @param {number}  opts.linesCount           - Nombre de lignes affichées
     * @param {number}  opts.unvalidatedCount     - Lignes exclues (statut ≠ VALIDEE)
     * @param {boolean} [opts.loading]            - Chargement en cours
     * @returns {Object|null}  null si le tableau n'est pas vide
     */
    window.LettrageUI.computeEmptyState = function (opts) {
        opts = opts || {};

        var loading          = !!opts.loading;
        var hasFilters       = !!opts.hasFilters;
        var linesCount       = Number(opts.linesCount || 0);
        var unvalidatedCount = Number(opts.unvalidatedCount || 0);

        // 1) Chargement
        if (loading) {
            return {
                type: 'loading',
                icon: 'fas fa-spinner fa-spin',
                iconColor: '',
                title: 'Chargement...',
                hintHtml: ''
            };
        }

        // 2) Aucun filtre appliqué
        if (!hasFilters) {
            return {
                type: 'no-filters',
                icon: 'fas fa-mouse-pointer',
                iconColor: '',
                title: 'Veuillez sélectionner un compte de tiers.',
                hintHtml:
                    'Le lettrage permet de rapprocher les factures et les règlements. ' +
                    'Seules les écritures <b>validées</b> peuvent être lettrées.'
            };
        }

        // 3) Des lignes à afficher → pas d'état vide
        if (linesCount > 0) return null;

        // 4) Vide + lignes exclues pour statut ≠ VALIDEE
        if (unvalidatedCount > 0) {
            return {
                type: 'unvalidated-only',
                icon: 'fas fa-hourglass-half',
                iconColor: '#D97706',
                title: 'Aucune écriture validée à lettrer.',
                hintHtml:
                    '<b>' + unvalidatedCount + '</b> ligne(s) de ce compte sont exclues : ' +
                    'leur écriture n\'est pas encore <b>validée</b> ' +
                    '(statut ≠ VALIDEE). Validez d\'abord ces écritures pour les lettrer.'
            };
        }

        // 5) Vide + aucune ligne exclue → compte à jour
        return {
            type: 'all-clear',
            icon: 'fas fa-check-circle',
            iconColor: '#10B981',
            title: 'Aucune ligne lettrable.',
            hintHtml:
                'Ce compte est totalement à jour ' +
                '(toutes les écritures validées sont lettrées).'
        };
    };

    /**
     * Affiche une erreur en bénéficiant de la traduction SQL si disponible.
     * Fallback sur Swal puis sur alert().
     */
    window.LettrageUI.showError = function (rawMessage) {
        var raw = rawMessage == null ? '' : String(rawMessage);

        // Si SqlErrors est chargé et reconnaît le message → il gère l'affichage
        if (window.SqlErrors && typeof window.SqlErrors.translate === 'function') {
            var info = window.SqlErrors.translate(raw);
            if (info && info.matched) {
                window.SqlErrors.show(raw);
                return;
            }
        }

        // Fallback
        if (typeof Swal !== 'undefined') {
            Swal.fire('Erreur', raw, 'error');
        } else {
            alert(raw);
        }
    };

})();
