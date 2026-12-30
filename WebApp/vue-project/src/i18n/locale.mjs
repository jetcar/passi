export const supportedLocales = ['en', 'et', 'ru', 'de', 'fr', 'es']
export const fallbackLocale = 'en'
export const localeStorageKey = 'passi.locale'
export const localeCookieName = 'passi_locale'

export const localeOptions = [
  { code: 'en', label: 'English' },
  { code: 'et', label: 'Eesti' },
  { code: 'ru', label: 'Русский' },
  { code: 'de', label: 'Deutsch' },
  { code: 'fr', label: 'Français' },
  { code: 'es', label: 'Español' },
]

export function normalizeLocale(value) {
  if (typeof value !== 'string') return null
  const code = value.trim().toLowerCase().split(/[-_]/)[0]
  return supportedLocales.includes(code) ? code : null
}

function readLocaleCookie() {
  if (typeof document === 'undefined' || typeof document.cookie !== 'string') return null
  const pairs = document.cookie.split(';')
  for (const part of pairs) {
    const idx = part.indexOf('=')
    if (idx <= 0) continue
    const name = part.slice(0, idx).trim()
    if (name === localeCookieName) {
      return normalizeLocale(decodeURIComponent(part.slice(idx + 1).trim()))
    }
  }
  return null
}

function writeLocaleCookie(locale) {
  if (typeof document === 'undefined') return
  try {
    const host = typeof location !== 'undefined' ? location.hostname.toLowerCase() : ''
    const isPassi = host === 'passi.cloud' || host.endsWith('.passi.cloud')
    const domain = isPassi ? '; Domain=.passi.cloud; Secure' : ''
    document.cookie = `${localeCookieName}=${encodeURIComponent(locale)}; Path=/; Max-Age=31536000; SameSite=Lax${domain}`
  } catch {
    // Ignore cookie errors in restricted contexts.
  }
}

export function detectLocale(storage, browserLanguages = []) {
  const fromCookie = readLocaleCookie()
  if (fromCookie) return fromCookie

  try {
    const stored = normalizeLocale(storage?.getItem(localeStorageKey))
    if (stored) return stored
  } catch {
    // Storage may be unavailable in privacy-restricted browser contexts.
  }

  for (const language of browserLanguages) {
    const locale = normalizeLocale(language)
    if (locale) return locale
  }

  return fallbackLocale
}

export function persistLocale(storage, locale) {
  const normalized = normalizeLocale(locale) || fallbackLocale
  writeLocaleCookie(normalized)
  try {
    storage?.setItem(localeStorageKey, normalized)
  } catch {
    // Keep the active in-memory locale when storage is unavailable.
  }
  return normalized
}
