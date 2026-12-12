import { ref } from 'vue'

export const themeOptions = [
  { value: 'green', label: 'Vert QRCollect' },
  { value: 'light', label: 'Clair' },
  { value: 'dark', label: 'Sombre' },
  { value: 'midnight', label: 'Bleu nuit' },
  { value: 'black', label: 'Noir et or' },
  { value: 'floral', label: 'Vert forêt et rose poudré' },
]

const themeValues = new Set(themeOptions.map((theme) => theme.value))
const themeColors = {
  green: '#eef3f3',
  light: '#f8fafc',
  dark: '#111827',
  midnight: '#0b1640',
  black: '#111111',
  floral: '#f8efea',
}
const api = import.meta.env.VITE_API_URL || ''
export const activeTheme = ref('light')

export function applyTheme(theme) {
  if (!themeValues.has(theme)) {
    throw new Error('Le thème sélectionné n’est pas autorisé.')
  }
  activeTheme.value = theme
  document.documentElement.dataset.theme = theme
  const themeColor = document.querySelector('meta[name="theme-color"]')
  if (themeColor) themeColor.content = themeColors[theme]
}

export async function fetchGlobalTheme() {
  const controller = new AbortController()
  const timeout = window.setTimeout(() => controller.abort(), 5000)
  try {
    const response = await fetch(`${api}/api/theme`, {
      cache: 'no-store',
      credentials: 'same-origin',
      signal: controller.signal,
    })
    let data = {}
    try { data = await response.json() } catch (_) {}
    if (!response.ok) {
      const message = typeof data.detail === 'string'
        ? data.detail
        : 'Impossible de récupérer le thème global.'
      throw new Error(message)
    }
    if (!themeValues.has(data.theme)) {
      throw new Error('Le serveur a renvoyé un thème non reconnu.')
    }
    return data.theme
  } finally {
    window.clearTimeout(timeout)
  }
}

export function startThemeSynchronization() {
  let requestInProgress = false
  let errorReported = false
  const interval = window.setInterval(async () => {
    if (requestInProgress) return
    requestInProgress = true
    try {
      const theme = await fetchGlobalTheme()
      if (theme !== activeTheme.value) applyTheme(theme)
      errorReported = false
    } catch (error) {
      if (!errorReported) {
        console.error('Échec de synchronisation du thème global.', error)
        errorReported = true
      }
    } finally {
      requestInProgress = false
    }
  }, 5000)
  return () => window.clearInterval(interval)
}
