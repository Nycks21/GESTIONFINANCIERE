<script setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { activeTheme, applyTheme, themeOptions } from '../theme'

const api = import.meta.env.VITE_API_URL || ''
const token = ref(localStorage.getItem('qrcollect_admin_token') || '')
const selectedTheme = ref(activeTheme.value)
const themeSaving = ref(false)
const password = ref('')
const loginError = ref('')
const publication = ref(true)
const publicationMessage = ref('')
const dashboard = ref(null)
const usersPage = ref(1)
const usersPageSize = ref(10)
const userPageSizes = [5, 10, 20, 50, 100, 200, 0]
const currentView = ref('overview')
const recycleItems = ref([])
const recycleLoading = ref(false)
const actionInProgress = ref(false)
const confirmation = ref(null)
const toast = ref(null)
const qrUrl = `${window.location.origin}/evenement/QR-COLLECT`
const previewUser = ref(null)
const previewLoading = ref(false)
const previewError = ref('')
const recoveryRows = ref([])
const recoveryClock = ref(Date.now())
let recoveryTimer
let recoveryRefreshTimer
const paginationSummary = computed(() => {
  if (!dashboard.value || dashboard.value.usersTotal === 0) {
    return 'Aucune inscription'
  }
  const { usersPage: page, usersPageSize: pageSize, usersTotal } = dashboard.value
  const first = pageSize === 0 ? 1 : (page - 1) * pageSize + 1
  const last = pageSize === 0 ? usersTotal : Math.min(page * pageSize, usersTotal)
  return `Affichage de ${first.toLocaleString('fr-FR')} à ${last.toLocaleString('fr-FR')} sur ${usersTotal.toLocaleString('fr-FR')} inscriptions`
})

async function apiRequest(path, options = {}) {
  const response = await fetch(`${api}${path}`, {
    ...options,
    headers: { 'Content-Type': 'application/json', ...(options.headers || {}), Authorization: `Bearer ${token.value}` },
  })
  const body = await response.text()
  let data = null
  if (body.trim()) {
    try {
      data = JSON.parse(body)
    } catch {
      if (response.ok) {
        throw new Error(`L’API a renvoyé une réponse invalide (HTTP ${response.status}).`)
      }
      throw new Error(body)
    }
  }
  if (!response.ok) {
    throw new Error(data?.detail || `L’API a répondu avec le statut HTTP ${response.status}.`)
  }
  if (response.status !== 204 && data === null) {
    throw new Error(`L’API a renvoyé une réponse vide (HTTP ${response.status}).`)
  }
  return data
}

async function login() {
  loginError.value = ''
  try {
    const data = await apiRequest('/api/admin/login', {
      method: 'POST',
      headers: {},
      body: JSON.stringify({ password: password.value }),
    })
    token.value = data.token
    localStorage.setItem('qrcollect_admin_token', token.value)
    await loadDashboard()
  } catch (error) { loginError.value = error.message }
}

async function loadDashboard() {
  if (!token.value) return
  try {
    dashboard.value = await apiRequest(
      `/api/admin/dashboard?page=${usersPage.value}&page_size=${usersPageSize.value}`,
    )
    usersPage.value = dashboard.value.usersPage
    usersPageSize.value = dashboard.value.usersPageSize
    publication.value = dashboard.value.publicationActive
  } catch (error) {
    if (error.message.includes('Authentification')) {
      token.value = ''
      localStorage.removeItem('qrcollect_admin_token')
    } else {
      showToast(error.message, 'error')
    }
  }
}

async function changeUsersPage(event) {
  usersPage.value = Number(event.target.value)
  await loadDashboard()
}

async function changeUsersPageSize(event) {
  usersPageSize.value = Number(event.target.value)
  usersPage.value = 1
  await loadDashboard()
}

async function navigateUsersPage(page) {
  usersPage.value = page
  await loadDashboard()
}

async function loadRecycle() {
  if (!token.value) return
  recycleLoading.value = true
  try {
    recycleItems.value = await apiRequest('/api/admin/recycle')
  } catch (error) {
    showToast(error.message, 'error')
  } finally {
    recycleLoading.value = false
  }
}

watch(activeTheme, (theme) => {
  selectedTheme.value = theme
})

watch(currentView, (view) => {
  if (view === 'recovery') loadRecoveryCodes()
})

async function changeTheme() {
  if (!token.value || themeSaving.value) return
  themeSaving.value = true
  try {
    const data = await apiRequest('/api/admin/theme', {
      method: 'PUT',
      body: JSON.stringify({ theme: selectedTheme.value }),
    })
    applyTheme(data.theme)
    const themeLabel = themeOptions.find((theme) => theme.value === data.theme)?.label || data.theme
    showToast(`Le thème « ${themeLabel} » est appliqué aux deux interfaces.`)
  } catch (error) {
    selectedTheme.value = activeTheme.value
    showToast(error.message, 'error')
  } finally {
    themeSaving.value = false
  }
}

function showToast(message, type = 'success') {
  toast.value = { message, type }
}

function showRecycle() {
  currentView.value = 'recycle'
  loadRecycle()
}

function confirmDelete(user) {
  confirmation.value = {
    action: 'delete',
    id: user.id,
    title: 'Déplacer cette inscription vers la corbeille ?',
    message: `L’inscription ${user.code} et ses photos seront conservées et pourront être restaurées.`,
    confirmLabel: 'Supprimer',
  }
}

function confirmRestore(item) {
  confirmation.value = {
    action: 'restore',
    id: item.id,
    title: 'Restaurer cette inscription ?',
    message: `L’inscription ${item.code} réapparaîtra dans la vue d’ensemble.`,
    confirmLabel: 'Restaurer',
  }
}

function confirmPermanentDelete(item) {
  confirmation.value = {
    action: 'permanentDelete',
    id: item.id,
    title: 'Supprimer définitivement cette inscription ?',
    message: `L’inscription ${item.code}, son texte et ses photos seront définitivement supprimés. Cette action est irréversible.`,
    confirmLabel: 'Supprimer définitivement',
  }
}

async function runConfirmedAction() {
  const action = confirmation.value
  if (!action || actionInProgress.value) return

  actionInProgress.value = true
  try {
    if (action.action === 'delete') {
      const result = await apiRequest(`/api/admin/users/${encodeURIComponent(action.id)}/recycle`, {
        method: 'DELETE',
      })
      confirmation.value = null
      if (previewUser.value?.id === action.id) closePreview()
      await loadDashboard()
      showToast(result.message)
    } else if (action.action === 'restore') {
      const result = await apiRequest(`/api/admin/recycle/${encodeURIComponent(action.id)}/restore`, {
        method: 'POST',
      })
      confirmation.value = null
      await Promise.all([loadDashboard(), loadRecycle()])
      showToast(result.message)
    } else if (action.action === 'permanentDelete') {
      const result = await apiRequest(`/api/admin/recycle/${encodeURIComponent(action.id)}`, {
        method: 'DELETE',
      })
      confirmation.value = null
      await Promise.all([loadDashboard(), loadRecycle()])
      showToast(result.message)
    }
  } catch (error) {
    if (action.action === 'permanentDelete') {
      await loadRecycle()
      if (!recycleItems.value.some((item) => item.id === action.id)) {
        confirmation.value = null
      }
    }
    showToast(error.message, 'error')
  } finally {
    actionInProgress.value = false
  }
}

function formatDate(value) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString('fr-FR')
}

async function showPreview(user) {
  previewUser.value = { ...user, content: null }
  previewLoading.value = true
  previewError.value = ''
  try {
    const data = await apiRequest(`/api/admin/users/${encodeURIComponent(user.id)}/preview`)
    if (previewUser.value?.id === user.id) previewUser.value = data
  } catch (error) {
    previewError.value = error.message
  } finally {
    previewLoading.value = false
  }
}

async function loadRecoveryCodes() {
  if (!token.value) return
  try {
    const rows = await apiRequest('/api/admin/account-recovery-codes')
    const previous = JSON.stringify(recoveryRows.value)
    const next = JSON.stringify(rows)
    if (previous !== next) recoveryRows.value = rows
  } catch (error) {
    showToast(error.message, 'error')
  }
}

function removeExpiredRecoveryRows() {
  const now = recoveryClock.value
  recoveryRows.value = recoveryRows.value.filter((row) => {
    const expires = new Date(row.expiresAt).getTime()
    return Number.isFinite(expires) && expires > now
  })
}

function formatRecoveryRemaining(expiresAt) {
  const expires = new Date(expiresAt).getTime()
  const remainingSeconds = Number.isFinite(expires)
    ? Math.max(0, Math.ceil((expires - recoveryClock.value) / 1000))
    : 0
  const minutes = String(Math.floor(remainingSeconds / 60)).padStart(2, '0')
  const seconds = String(remainingSeconds % 60).padStart(2, '0')
  return `${minutes}:${seconds}`
}

function closePreview() {
  previewUser.value = null
  previewError.value = ''
}

function previewPhotoUrl(url) {
  return url.startsWith('http') ? url : `${api}${url}`
}

async function setPublication(active) {
  try {
    const data = await apiRequest('/api/admin/publication', {
      method: 'PUT',
      body: JSON.stringify({ active, message: publicationMessage.value }),
    })
    publication.value = data.active
    await loadDashboard()
  } catch (error) { loginError.value = error.message }
}

function logout() {
  token.value = ''
  localStorage.removeItem('qrcollect_admin_token')
  dashboard.value = null
  recycleItems.value = []
  recoveryRows.value = []
  currentView.value = 'overview'
  confirmation.value = null
  toast.value = null
}

onMounted(() => {
  loadDashboard()
  recoveryTimer = setInterval(() => {
    recoveryClock.value = Date.now()
    removeExpiredRecoveryRows()
  }, 1000)
  recoveryRefreshTimer = setInterval(() => {
    if (currentView.value === 'recovery' && token.value) loadRecoveryCodes()
  }, 5000)
})

onBeforeUnmount(() => {
  if (recoveryTimer) clearInterval(recoveryTimer)
  if (recoveryRefreshTimer) clearInterval(recoveryRefreshTimer)
})
</script>

<template>
  <main class="admin-shell">
    <aside class="admin-sidebar">
      <div class="brand light"><span class="brand-mark">QC</span><b>QR COLLECT</b></div>
      <nav v-if="token">
        <button :class="{ selected: currentView === 'overview' }" @click="currentView = 'overview'">Vue d’ensemble</button>
        <button :class="{ selected: currentView === 'recovery' }" @click="currentView = 'recovery'">Récupération d’accès</button>
        <button :class="{ selected: currentView === 'recycle' }" @click="showRecycle">Corbeille</button>
      </nav>
      <div v-if="token" class="theme-control">
        <label for="theme-select">THÈME GLOBAL</label>
        <select id="theme-select" v-model="selectedTheme" :disabled="themeSaving" @change="changeTheme">
          <option v-for="theme in themeOptions" :key="theme.value" :value="theme.value">
            {{ theme.label }}
          </option>
        </select>
      </div>
      <button v-if="token" class="logout" @click="logout">Déconnexion</button>
    </aside>

    <section v-if="!token" class="login-wrap">
      <div class="login-card">
        <div class="brand"><span class="brand-mark">QC</span><b>Administration</b></div>
        <h1>Connexion administrateur</h1>
        <p>Accédez au tableau de bord de collecte.</p>
        <label>Mot de passe<input v-model="password" type="password" @keyup.enter="login" /></label>
        <div v-if="loginError" class="notice">{{ loginError }}</div>
        <button class="primary" @click="login">Se connecter</button>
      </div>
    </section>

    <section v-else class="admin-content">
      <header>
        <div><p>ADMINISTRATION</p><h1>{{ currentView === 'recycle' ? 'Corbeille' : currentView === 'recovery' ? 'Récupération d’accès' : 'Tableau de bord' }}</h1></div>
        <div :class="['publication-badge', { off: !publication }]">{{ publication ? 'ACTIVE' : 'ARRÊTÉE' }}</div>
      </header>

      <template v-if="currentView === 'overview'">
        <div class="stats-grid" v-if="dashboard">
          <article><span>Utilisateurs</span><b>{{ dashboard.totalUsers }}</b><small>Total inscrits</small></article>
          <article><span>Validées</span><b>{{ dashboard.validated }}</b><small>Inscriptions confirmées</small></article>
          <article><span>En attente</span><b>{{ dashboard.pending }}</b><small>Non validées</small></article>
          <article><span>Photos</span><b>{{ dashboard.photos }}</b><small>Images enregistrées</small></article>
        </div>

        <div class="admin-grid">
          <section class="admin-card publication-card">
            <h2>Publication</h2>
            <p>Contrôle l’accès public aux inscriptions.</p>
            <label class="switch-row">
              <span>Collecte des contenus</span>
              <button :class="['switch', { on: publication }]" @click="setPublication(!publication)">
                <i></i>
              </button>
            </label>
            <label>Message de fermeture<textarea v-model="publicationMessage" rows="3" placeholder="Message affiché aux participants"></textarea></label>
          </section>

          <section class="admin-card qr-card">
            <h2>Lien QR</h2>
            <p>Copiez ce lien vers votre générateur de QR Code.</p>
            <div class="qr-placeholder"><div class="qr-grid"></div></div>
            <code>{{ qrUrl }}</code>
          </section>
        </div>

        <section class="admin-card users-card" v-if="dashboard">
          <h2>Dernières inscriptions</h2>
          <div class="table-wrap">
            <table class="admin-users-table">
              <thead><tr><th>ID</th><th>Nom</th><th>Téléphone</th><th>Date de création</th><th>Statut</th><th>Action</th></tr></thead>
              <tbody>
                <tr v-for="user in dashboard.usersList" :key="user.id">
                  <td data-label="ID">{{ user.code }}</td>
                  <td data-label="Nom">{{ user.nom }} {{ user.prenoms }}</td>
                  <td data-label="Téléphone">{{ user.telephone }}</td>
                  <td data-label="Date de création">{{ formatDate(user.dateCreation) }}</td>
                  <td class="status-cell" data-label="Statut">
                    <span :class="['status', user.statut === 'VALIDE' ? 'ok' : 'wait']">{{ user.statut }}</span>
                  </td>
                  <td class="action-cell" data-label="Action">
                    <div class="action-buttons">
                      <button class="preview-button" :disabled="previewLoading || actionInProgress" @click="showPreview(user)">Aperçu</button>
                      <button class="delete-button" :disabled="actionInProgress" @click="confirmDelete(user)">Supprimer</button>
                    </div>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
          <div class="table-footer">
              <p class="table-range">{{ paginationSummary }}</p>
              <div class="table-footer-controls">
                <label class="pagination-control">
                  <span>Lignes par page</span>
                  <select :value="usersPageSize" @change="changeUsersPageSize">
                    <option v-for="size in userPageSizes" :key="size" :value="size">
                      {{ size === 0 ? 'Tous' : size }}
                    </option>
                  </select>
                </label>
                <div class="page-navigation">
                  <button
                    class="pagination-button"
                    :disabled="!dashboard || dashboard.usersPage <= 1"
                    @click="navigateUsersPage(usersPage - 1)"
                  >
                    Précédent
                  </button>
                  <label class="page-selector">
                    <span>Page</span>
                    <select :value="usersPage" @change="changeUsersPage">
                      <option v-for="page in dashboard.usersPages" :key="page" :value="page">
                        {{ page }}
                      </option>
                    </select>
                    <span>sur {{ dashboard.usersPages }}</span>
                  </label>
                  <button
                    class="pagination-button"
                    :disabled="!dashboard || dashboard.usersPage >= dashboard.usersPages"
                    @click="navigateUsersPage(usersPage + 1)"
                  >
                    Suivante
                  </button>
                </div>
              </div>
          </div>
        </section>
      </template>

      <section v-else-if="currentView === 'recovery'" class="admin-card recovery-admin-card">
        <h2>Code de récupération</h2>
        <p>Les demandes faites depuis l’interface d’inscription apparaissent automatiquement ci-dessous.</p>
        <div class="recovery-table-wrap">
          <table class="recovery-table">
            <thead>
              <tr>
                <th>Nom + Prénom</th>
                <th>Numéro tél</th>
                <th>Code temporaire</th>
                <th>Minuteur</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in recoveryRows" :key="`${row.telephone}-${row.code}`">
                <td data-label="Nom + Prénom">{{ row.nom }} {{ row.prenoms }}</td>
                <td data-label="Numéro tél">{{ row.telephone }}</td>
                <td data-label="Code temporaire"><code>{{ row.code }}</code></td>
                <td data-label="Minuteur"><span class="recovery-minuter">{{ formatRecoveryRemaining(row.expiresAt) }}</span></td>
              </tr>
              <tr v-if="!recoveryRows.length">
                <td colspan="4" class="recovery-empty">Aucun code temporaire actif.</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="recovery-admin-warning">Ne communiquez jamais le code dans un canal public. Un seul code est autorisé par inscription et par minute.</p>
      </section>

      <section v-else-if="currentView === 'recycle'" class="admin-card users-card recycle-card">
        <h2>Inscriptions supprimées</h2>
        <p>Les inscriptions et leurs photos sont conservées jusqu’à leur restauration.</p>
        <p v-if="recycleLoading" class="preview-feedback">Chargement de la corbeille…</p>
        <p v-else-if="!recycleItems.length" class="recycle-empty">La corbeille est vide.</p>
        <div v-else class="table-wrap">
          <table class="recycle-table">
            <thead>
              <tr><th>ID</th><th>Utilisateur</th><th>Texte</th><th>Photos</th><th>Date de suppression</th><th>Statut</th></tr>
            </thead>
            <tbody>
              <tr v-for="item in recycleItems" :key="item.id">
                <td data-label="ID">{{ item.code }}</td>
                <td data-label="Utilisateur">{{ item.nom }} {{ item.prenoms }}<small>{{ item.telephone }}</small></td>
                <td data-label="Texte"><div class="recycle-text" :title="item.texte">{{ item.texte || 'Aucun texte enregistré.' }}</div></td>
                <td data-label="Photos">{{ item.photoCount }}</td>
                <td data-label="Date de suppression">{{ formatDate(item.dateSuppression) }}</td>
                <td class="recycle-status" data-label="Statut">
                  <span class="status deleted">Corbeille</span>
                  <button class="restore-button" :disabled="actionInProgress" @click="confirmRestore(item)">Restaurer</button>
                  <button class="delete-button" :disabled="actionInProgress" @click="confirmPermanentDelete(item)">Supprimer définitivement</button>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </section>

      <div v-if="previewUser" class="preview-overlay" @click.self="closePreview">
        <section class="admin-preview-modal" role="dialog" aria-modal="true" aria-labelledby="preview-title">
          <header class="preview-modal-header">
            <div>
              <p>CONTRIBUTION DE {{ previewUser.code }}</p>
              <h2 id="preview-title">{{ previewUser.nom }} {{ previewUser.prenoms }}</h2>
            </div>
            <button class="preview-close" aria-label="Fermer l’aperçu" @click="closePreview">×</button>
          </header>

          <p v-if="previewLoading" class="preview-feedback">Chargement de la contribution…</p>
          <p v-else-if="previewError" class="preview-feedback error">{{ previewError }}</p>
          <template v-else-if="previewUser.content">
            <div class="preview-text">
              <small>Texte</small>
              <p v-if="previewUser.content?.texte">{{ previewUser.content.texte }}</p>
              <p v-else class="preview-muted">Aucun texte fourni.</p>
            </div>
            <div class="admin-preview-photos">
              <a v-for="photo in previewUser.content.photos" :key="photo.name"
                 :href="previewPhotoUrl(photo.url)" target="_blank" rel="noopener noreferrer">
                <img :src="previewPhotoUrl(photo.thumbnail || photo.url)" :alt="photo.name" />
                <span>Photo {{ photo.order }}</span>
              </a>
              <p v-if="!previewUser.content.photos.length" class="preview-muted">Aucune photo téléversée.</p>
            </div>
          </template>
        </section>
      </div>

      <div v-if="confirmation" class="preview-overlay" @click.self="confirmation = null">
        <section class="confirm-modal" role="alertdialog" aria-modal="true" aria-labelledby="confirm-title">
          <h2 id="confirm-title">{{ confirmation.title }}</h2>
          <p>{{ confirmation.message }}</p>
          <div class="confirm-actions">
            <button class="ghost" :disabled="actionInProgress" @click="confirmation = null">Annuler</button>
            <button
              :class="confirmation.action === 'restore' ? 'restore-button' : 'delete-button'"
              :disabled="actionInProgress"
              @click="runConfirmedAction"
            >
              {{ actionInProgress ? 'Traitement…' : confirmation.confirmLabel }}
            </button>
          </div>
        </section>
      </div>
    </section>

    <div v-if="toast" :class="['admin-toast', toast.type]" role="status" aria-live="polite">
      <span>{{ toast.message }}</span>
      <button aria-label="Fermer le message" @click="toast = null">×</button>
    </div>
  </main>
</template>
