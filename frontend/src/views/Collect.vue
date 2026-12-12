<script setup>
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'

const api = import.meta.env.VITE_API_URL || ''
const step = ref(1)
const publication = ref({ active: true, message: '' })
const profile = ref({ nom: '', prenoms: '', telephone: '' })
const user = ref(null)
const texte = ref('')
const rowVersion = ref(null)
const photos = ref([])
const notice = ref('')
const toast = ref(null)
const uploading = ref({})
const cooldownSeconds = ref(0)
const sessionReady = ref(false)
const submittingProfile = ref(false)
const returningToRegistration = ref(false)
const recoveryMode = ref(false)
const recoveryStep = ref(1)
const recoveryPhone = ref('')
const recoveryCode = ref('')
const recoverySubmitting = ref(false)
const recoveryCooldownSeconds = ref(0)
const maxPhotos = 4

const remaining = computed(() => 5000 - texte.value.length)
const currentStep = computed(() => Math.min(step.value, 3))
const formattedCooldown = computed(() => {
  const minutes = String(Math.floor(cooldownSeconds.value / 60)).padStart(2, '0')
  const seconds = String(cooldownSeconds.value % 60).padStart(2, '0')
  return `${minutes}:${seconds}`
})
const formattedRecoveryCooldown = computed(() => {
  const minutes = String(Math.floor(recoveryCooldownSeconds.value / 60)).padStart(2, '0')
  const seconds = String(recoveryCooldownSeconds.value % 60).padStart(2, '0')
  return `${minutes}:${seconds}`
})
let cooldownTimer
let recoveryCooldownTimer
let toastTimer
const recoveryCooldownStorageKey = 'qrcollect_recovery_cooldown'

function apiErrorMessage(detail, fallback = 'Une erreur est survenue.') {
  if (typeof detail === 'string' && detail.trim()) return detail
  if (Array.isArray(detail)) {
    return detail.map((item) => {
      if (typeof item === 'string') return item
      if (!item || typeof item !== 'object') return ''
      const location = Array.isArray(item.loc)
        ? item.loc.filter((part) => part !== 'body' && part !== 'query').join('.')
        : ''
      const message = item.msg || item.message
      if (message === 'Field required') return `Le champ ${location || 'demandé'} est obligatoire.`
      if (message) return location ? `${location} : ${message}` : message
      return location ? `Erreur sur le champ ${location}.` : ''
    }).filter(Boolean).join(' ') || fallback
  }
  if (detail && typeof detail === 'object') {
    if (typeof detail.message === 'string') return detail.message
    if (typeof detail.msg === 'string') return detail.msg
  }
  return fallback
}

function showToast(message, type = 'info') {
  toast.value = { message, type }
  if (toastTimer) clearTimeout(toastTimer)
  toastTimer = setTimeout(() => { toast.value = null }, 6000)
}

function dismissToast() {
  toast.value = null
  if (toastTimer) clearTimeout(toastTimer)
}

function setRecoveryCooldown(seconds, phone = recoveryPhone.value, persist = true) {
  if (recoveryCooldownTimer) clearInterval(recoveryCooldownTimer)
  recoveryCooldownSeconds.value = Math.max(0, Math.ceil(Number(seconds) || 0))
  recoveryPhone.value = phone
  recoveryMode.value = false
  recoveryStep.value = 1
  recoveryCode.value = ''

  if (recoveryCooldownSeconds.value <= 0) return
  if (persist) {
    try {
      localStorage.setItem(recoveryCooldownStorageKey, JSON.stringify({
        phone,
        expiresAt: Date.now() + recoveryCooldownSeconds.value * 1000,
      }))
    } catch (error) {
      console.error('Impossible de mémoriser le délai de récupération.', error)
    }
  }
  recoveryCooldownTimer = setInterval(() => {
    recoveryCooldownSeconds.value = Math.max(0, recoveryCooldownSeconds.value - 1)
    if (recoveryCooldownSeconds.value === 0) {
      clearInterval(recoveryCooldownTimer)
      recoveryCooldownTimer = null
      try {
        localStorage.removeItem(recoveryCooldownStorageKey)
      } catch (error) {
        console.error('Impossible de supprimer le délai de récupération mémorisé.', error)
      }
    }
  }, 1000)
}

function restoreRecoveryCooldown() {
  try {
    const stored = JSON.parse(localStorage.getItem(recoveryCooldownStorageKey) || 'null')
    if (!stored || !Number.isFinite(stored.expiresAt)) return
    const seconds = Math.ceil((stored.expiresAt - Date.now()) / 1000)
    if (seconds > 0) setRecoveryCooldown(seconds, stored.phone || '', false)
    else localStorage.removeItem(recoveryCooldownStorageKey)
  } catch (error) {
    localStorage.removeItem(recoveryCooldownStorageKey)
    console.error('Impossible de restaurer le délai de récupération.', error)
  }
}

async function request(path, options = {}) {
  const response = await fetch(`${api}${path}`, { credentials: 'include', ...options })
  let data = {}
  try { data = await response.json() } catch (_) {}
  if (!response.ok) {
    const error = new Error(apiErrorMessage(data.detail))
    error.retryAfter = Number(
      response.headers.get('Retry-After') || data.detail?.retry_after_seconds || 0,
    )
    error.status = response.status
    error.code = data.detail?.code
    throw error
  }
  return data
}

async function loadStatus() {
  try { publication.value = await request('/api/publication/status') }
  catch (error) { notice.value = error.message }
}

function setCooldown(seconds) {
  if (cooldownTimer) clearInterval(cooldownTimer)
  cooldownSeconds.value = Math.max(0, Math.ceil(Number(seconds) || 0))
  if (cooldownSeconds.value > 0) {
    cooldownTimer = setInterval(() => {
      cooldownSeconds.value = Math.max(0, cooldownSeconds.value - 1)
      if (cooldownSeconds.value === 0) clearInterval(cooldownTimer)
    }, 1000)
  }
}

async function loadRegistrationSession() {
  try {
    const state = await request('/api/registration/session')
    setCooldown(state.remainingSeconds)
  } catch (error) {
    notice.value = error.message
  } finally {
    sessionReady.value = true
  }
}

function resetRegistration() {
  profile.value = { nom: '', prenoms: '', telephone: '' }
  user.value = null
  texte.value = ''
  rowVersion.value = null
  photos.value = []
  uploading.value = {}
  notice.value = ''
}

function applyProfile(data) {
  if (!data || !data.content) {
    throw new Error('Réponse du serveur incomplète : les données du contenu n’ont pas été reçues.')
  }
  user.value = data
  profile.value = { nom: data.nom, prenoms: data.prenoms, telephone: data.telephone }
  texte.value = data.content.texte
  rowVersion.value = data.content.rowVersion
  photos.value = data.content.photos
  step.value = 2
}

async function loadAccountSession() {
  try {
    applyProfile(await request('/api/account/session'))
  } catch (error) {
    if (error.status !== 401) {
      showToast(error.message, 'error')
    }
  }
}

function startRecovery() {
  if (recoveryCooldownSeconds.value > 0) return
  notice.value = ''
  dismissToast()
  recoveryPhone.value = ''
  recoveryCode.value = ''
  recoveryStep.value = 1
  recoveryMode.value = true
}

function backToRegistration() {
  recoveryMode.value = false
  recoveryStep.value = 1
  recoveryPhone.value = ''
  recoveryCode.value = ''
  notice.value = ''
}

async function continueRecovery() {
  const phone = recoveryPhone.value.replace(/\D/g, '')
  if (phone.length < 6 || phone.length > 20) {
    showToast('Saisissez un numéro de téléphone valide.', 'error')
    return
  }
  recoveryPhone.value = phone
  try {
    await request('/api/account-recovery/request', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ telephone: phone }),
    })
  } catch (error) {
    if (error.code === 'account_recovery_locked') {
      setRecoveryCooldown(error.retryAfter, phone)
    }
    showToast(error.message, 'error')
    return
  }
  recoveryStep.value = 2
  showToast('Votre demande a été envoyée à l’administration. Saisissez le code temporaire reçu.')
}

async function verifyRecoveryCode() {
  if (recoverySubmitting.value) return
  recoverySubmitting.value = true
  dismissToast()
  try {
    const data = await request('/api/account-recovery/verify', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ telephone: recoveryPhone.value, code: recoveryCode.value }),
    })
    recoveryMode.value = false
    recoveryCode.value = ''
    applyProfile(data)
    showToast('Accès vérifié. Vous pouvez modifier vos informations et votre contenu.', 'success')
  } catch (error) {
    if (error.code === 'account_recovery_locked') {
      setRecoveryCooldown(error.retryAfter, recoveryPhone.value)
    }
    showToast(error.message, 'error')
  } finally {
    recoverySubmitting.value = false
  }
}

async function returnToRegistration() {
  if (returningToRegistration.value) return
  returningToRegistration.value = true
  notice.value = ''
  try {
    const state = await request('/api/registration/cooldown', { method: 'POST' })
    setCooldown(state.remainingSeconds)
    resetRegistration()
    recoveryMode.value = false
    step.value = 1
  } catch (error) {
    if (error.retryAfter > 0) setCooldown(error.retryAfter)
    notice.value = error.message
  } finally {
    returningToRegistration.value = false
  }
}

async function continueFromProfile() {
  if (submittingProfile.value || !sessionReady.value) return
  if (!user.value && cooldownSeconds.value > 0) return
  notice.value = ''
  submittingProfile.value = true
  try {
    if (!user.value) {
      const data = await request('/api/users/register', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(profile.value),
      })
      setCooldown(data.cooldownSeconds)
      applyProfile(data)
    } else {
      const data = await request('/api/users/me', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(profile.value),
      })
      applyProfile(data)
    }
  } catch (error) {
    notice.value = error.message
  } finally {
    submittingProfile.value = false
  }
}

async function saveText() {
  notice.value = ''
  try {
    const saved = await request('/api/contents', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ texte: texte.value, row_version: rowVersion.value }),
    })
    rowVersion.value = saved.rowVersion
    notice.value = 'Texte enregistré.'
  } catch (error) { notice.value = error.message }
}

async function uploadPhoto(event) {
  const file = event.target.files?.[0]
  if (!file || !user.value) return
  if (photos.value.length >= maxPhotos) {
    notice.value = 'Vous pouvez enregistrer quatre photos au maximum.'
    return
  }
  const order = photos.value.length + 1
  const key = `${user.value.code}-${order}-${crypto.randomUUID()}`
  uploading.value[order] = 0
  const form = new FormData()
  form.append('file', file)
  try {
    const xhr = new XMLHttpRequest()
    const result = await new Promise((resolve, reject) => {
      xhr.open('POST', `${api}/api/photos/upload?order=${order}&idempotence_key=${encodeURIComponent(key)}`)
      xhr.withCredentials = true
      xhr.upload.onprogress = (progress) => {
        uploading.value[order] = progress.lengthComputable ? Math.round(progress.loaded / progress.total * 100) : 0
      }
      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) resolve(JSON.parse(xhr.responseText))
        else {
          try {
            const data = JSON.parse(xhr.responseText)
            reject(new Error(apiErrorMessage(data.detail, 'Téléversement impossible.')))
          } catch (_) { reject(new Error('Téléversement impossible.')) }
        }
      }
      xhr.onerror = () => reject(new Error('Problème réseau pendant le téléversement.'))
      xhr.send(form)
    })
    photos.value.push({
      name: result.name,
      order: result.order,
      status: result.status,
      url: `${api}/storage/originals/${result.name}`,
      thumbnail: `${api}/storage/thumbnails/${result.name.replace(/\.[^.]+$/, '')}_thumb${result.name.substring(result.name.lastIndexOf('.'))}`,
    })
    uploading.value[order] = 100
  } catch (error) { notice.value = error.message }
  event.target.value = ''
}

async function removePhoto(photo) {
  try {
    await request(`/api/photos/${encodeURIComponent(photo.name)}`, { method: 'DELETE' })
    photos.value = photos.value.filter((item) => item.name !== photo.name)
  } catch (error) { notice.value = error.message }
}

async function loadPreview() {
  await saveText()
  try {
    const preview = await request('/api/contents/preview')
    if (!preview || !preview.content) {
      throw new Error('Réponse du serveur incomplète : aperçu du contenu indisponible.')
    }
    user.value = preview
    texte.value = user.value.content.texte
    photos.value = user.value.content.photos.map((photo) => ({
      ...photo,
      url: photo.url.startsWith('http') ? photo.url : `${api}${photo.url}`,
      thumbnail: photo.thumbnail.startsWith('http') ? photo.thumbnail : `${api}${photo.thumbnail}`,
    }))
    step.value = 3
  } catch (error) { notice.value = error.message }
}

async function validate() {
  try {
    await request('/api/contents/validate', { method: 'POST' })
    step.value = 4
  } catch (error) { notice.value = error.message }
}

onMounted(() => {
  restoreRecoveryCooldown()
  loadStatus()
  loadRegistrationSession()
  loadAccountSession()
})
onBeforeUnmount(() => {
  if (cooldownTimer) clearInterval(cooldownTimer)
  if (recoveryCooldownTimer) clearInterval(recoveryCooldownTimer)
  if (toastTimer) clearTimeout(toastTimer)
})
</script>

<template>
  <main class="collect-shell">
    <div class="brand"><span class="brand-mark">QC</span><b>QR COLLECT</b></div>
    <section v-if="!publication.active" class="closed-card">
      <div class="closed-icon">!</div>
      <h1>Application fermée</h1>
      <p>{{ publication.message || 'Les inscriptions sont temporairement interrompues.' }}</p>
    </section>

    <section v-else class="collect-card">
      <template v-if="recoveryMode">
        <div class="panel recovery-panel">
          <p class="eyebrow">ACCÈS AU COMPTE</p>
          <template v-if="recoveryStep === 1">
            <h1>Déjà inscrit ?</h1>
            <p class="muted">Saisissez le numéro associé à votre inscription.</p>
            <form @submit.prevent="continueRecovery">
              <label class="full-field">
                Téléphone
                <input v-model.trim="recoveryPhone" type="tel" autocomplete="tel" placeholder="+261 34 00 000 00" />
              </label>
              <div class="recovery-actions">
                <button type="button" class="ghost" @click="backToRegistration">Retour</button>
                <button type="submit" class="primary">Continuer</button>
              </div>
            </form>
          </template>
          <template v-else>
            <h1>Vérifier votre accès</h1>
            <p class="muted">Saisissez le code temporaire remis après vérification de votre identité.</p>
            <form @submit.prevent="verifyRecoveryCode">
              <label class="full-field">
                Code de récupération
                <input
                  v-model.trim="recoveryCode"
                  type="text"
                  inputmode="numeric"
                  autocomplete="one-time-code"
                  maxlength="6"
                  pattern="[0-9]{6}"
                  placeholder="000000"
                />
              </label>
              <div class="recovery-actions">
                <button type="button" class="ghost" :disabled="recoverySubmitting" @click="recoveryStep = 1; notice = ''">Retour</button>
                <button type="submit" class="primary" :disabled="!recoveryCode || recoverySubmitting">
                  {{ recoverySubmitting ? 'Vérification…' : 'Continuer' }}
                </button>
              </div>
            </form>
          </template>
        </div>
      </template>
      <template v-else>
      <div class="steps">
        <div :class="{ active: currentStep >= 1, done: currentStep > 1 }"><span>1</span><small>Profil</small></div>
        <div :class="{ active: currentStep >= 2, done: currentStep > 2 }"><span>2</span><small>Contenu</small></div>
        <div :class="{ active: currentStep >= 3, done: currentStep > 3 }"><span>3</span><small>Aperçu</small></div>
      </div>

      <div v-if="notice" class="notice">{{ notice }}</div>
      <div v-if="step === 1 && cooldownSeconds > 0" class="notice">
        Vous pourrez ajouter un nouveau profil dans {{ formattedCooldown }}.
      </div>
      <div v-if="step === 1 && recoveryCooldownSeconds > 0" class="notice">
        L’accès « Déjà inscrit » sera de nouveau disponible dans {{ formattedRecoveryCooldown }}.
      </div>

      <div v-if="step === 1" class="panel">
        <p class="eyebrow">ÉTAPE 1 SUR 3</p>
        <h1>Vos informations</h1>
        <p class="muted">Veuillez remplir les champs suivants.</p>
        <div class="field-grid">
          <label>Nom<input v-model.trim="profile.nom" maxlength="100" placeholder="Votre nom" /></label>
          <label>Prénoms<input v-model.trim="profile.prenoms" maxlength="150" placeholder="Vos prénoms" /></label>
          <label>Téléphone<input v-model.trim="profile.telephone" type="tel" placeholder="+261 34 00 000 00" :readonly="!!user" /></label>
        </div>
        <div class="profile-actions">
          <button
            class="primary"
            :disabled="!profile.nom || !profile.prenoms || !profile.telephone || !sessionReady || submittingProfile || (!user && cooldownSeconds > 0)"
            @click="continueFromProfile"
          >
            {{ !user && cooldownSeconds > 0 ? `CONFIRMER · ${formattedCooldown}` : user ? 'Enregistrer les modifications' : 'Continuer' }}
          </button>
          <button
            type="button"
            class="secondary"
            :disabled="recoveryCooldownSeconds > 0"
            @click="startRecovery"
          >
            {{ recoveryCooldownSeconds > 0 ? `Déjà inscrit · ${formattedRecoveryCooldown}` : 'Déjà inscrit' }}
          </button>
        </div>
      </div>

      <div v-else-if="step === 2" class="panel">
        <p class="eyebrow">ÉTAPE 2 SUR 3</p>
        <h1>Votre message</h1>
        <label class="full-field">
          <span>Votre texte <b>{{ texte.length }} / 5000</b></span>
          <textarea v-model="texte" maxlength="5000" rows="7" placeholder="Rédigez votre texte ici..."></textarea>
        </label>
        <button class="secondary" @click="saveText">Enregistrer le texte</button>

        <div class="photo-head">
          <div><h2>Photos</h2><p>Vous pouvez ajouter jusqu’à 4 photos · 5 Mo chacune</p></div>
          <label class="upload-button" v-if="photos.length < maxPhotos">
            + Ajouter
            <input type="file" accept="image/jpeg,image/png,image/webp" @click="($event) => $event.target.value = ''" @change="uploadPhoto" />
          </label>
        </div>
        <div class="photo-grid">
          <div v-for="photo in photos" :key="photo.name" class="photo-item">
            <img :src="photo.thumbnail?.startsWith('http') ? photo.thumbnail : `${api}${photo.thumbnail}`" :alt="photo.name" />
            <button type="button" @click="removePhoto(photo)" aria-label="Supprimer">×</button>
          </div>
          <div v-for="n in Math.max(0, maxPhotos - photos.length)" :key="`empty-${n}`" class="photo-empty">PHOTO {{ photos.length + n }}</div>
        </div>
        <div v-for="(progress, order) in uploading" :key="order" v-show="progress < 100" class="progress-row">
          <span>Photo {{ order }}</span><div><i :style="{ width: `${progress}%` }"></i></div><b>{{ progress }}%</b>
        </div>
        <div class="actions">
          <button class="ghost" @click="step = 1">Retour</button>
          <button class="primary" @click="loadPreview">Aperçu</button>
        </div>
      </div>

      <div v-else-if="step === 3" class="panel preview-panel">
        <p class="eyebrow">DERNIÈRE ÉTAPE</p>
        <h1>Vérifiez votre contribution</h1>
        <div class="preview-info">
          <div><small>ID</small><b>{{ user.code }}</b></div>
          <div><small>Nom complet</small><b>{{ user.nom }} {{ user.prenoms }}</b></div>
          <div><small>Téléphone</small><b>{{ user.telephone }}</b></div>
        </div>
        <div class="preview-text"><small>Votre texte</small><p>{{ texte }}</p></div>
        <div class="photo-grid preview">
          <img v-for="photo in photos" :key="photo.name" :src="photo.url" :alt="photo.name" />
        </div>
        <div class="actions">
          <button class="ghost" @click="step = 2">Modifier</button>
          <button class="primary" @click="validate">Valider et quitter</button>
        </div>
      </div>

      <div v-else class="panel success-panel">
        <div class="success-icon">✓</div>
        <p class="eyebrow">VALIDATION CONFIRMÉE</p>
        <h1>Merci pour votre contribution</h1>
        <p>Votre contenu a été enregistré avec succès.</p>
        <button class="secondary" :disabled="returningToRegistration" @click="returnToRegistration">
          {{ returningToRegistration ? 'Confirmation…' : 'Retour vers l’étape 1' }}
        </button>
      </div>
      </template>
    </section>
    <div
      v-if="toast"
      :class="['collect-toast', toast.type]"
      :role="toast.type === 'error' ? 'alert' : 'status'"
      aria-live="polite"
    >
      <span>{{ toast.message }}</span>
      <button type="button" aria-label="Fermer la notification" @click="dismissToast">×</button>
    </div>
  </main>
</template>
