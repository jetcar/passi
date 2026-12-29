<script setup lang="ts">
import { RouterLink, RouterView, useRoute } from 'vue-router'
import { computed, ref, onMounted, onUnmounted, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { localeOptions, setLocale } from './i18n'

const API_URL = `/api/UserLoggedIn`

const route = useRoute()
const navbarRef = ref<HTMLElement | null>(null)
const navbarTogglerRef = ref<HTMLButtonElement | null>(null)
const navbarCollapseRef = ref<HTMLElement | null>(null)
const isLoggedIn = ref(false)
const userEmail = ref<string | null>(null)
const smartHomeAllowed = ref(false)
const canManageUsers = ref(false)
const isAnalyticsAdmin = ref(false)
const loggingOut = ref(false)
const ecoMobileOpen = ref(false)
const webmailUrl = '/webmail'
const SSO_TRIED_KEY = 'passi_web_sso_tried'
const { locale } = useI18n()
const selectedLocale = computed({
    get: () => locale.value,
    set: value => setLocale(value),
})
const loginUrl = computed(() => {
    const returnUrl = route.fullPath || '/'
    return `/login?returnUrl=${encodeURIComponent(returnUrl)}`
})

const closeMobileMenu = () => {
    const collapseEl = navbarCollapseRef.value
    const togglerEl = navbarTogglerRef.value
    if (!collapseEl || !togglerEl) return
    if (window.getComputedStyle(togglerEl).display === 'none') return
    if (collapseEl.classList.contains('show') && !collapseEl.classList.contains('collapsing')) {
        togglerEl.click()
    }
}

const onNavMenuClick = (event: MouseEvent) => {
    const target = event.target as HTMLElement | null
    if (!target) return
    if (target.closest('[data-bs-toggle]')) return
    if (target.closest('a, button')) {
        closeMobileMenu()
    }
}

const onDocumentClick = (event: MouseEvent) => {
    const target = event.target as Node | null
    if (!target || !navbarRef.value) return
    if (!navbarRef.value.contains(target)) {
        closeMobileMenu()
    }
}

watch(() => route.fullPath, () => {
    closeMobileMenu()
})

const sendPageBeacon = (path: string, includeReferrer: boolean) => {
    try {
        if (typeof navigator === 'undefined' || !navigator.sendBeacon) return
        const payload = JSON.stringify({
            app: 'passi',
            path: path || '/',
            referrer: includeReferrer ? (document.referrer || null) : null,
        })
        navigator.sendBeacon('/api/analytics/collect', new Blob([payload], { type: 'application/json' }))
    } catch {
        // ignore analytics transport errors
    }
}

watch(() => route.path, (newPath, oldPath) => {
    if (oldPath !== undefined && newPath !== oldPath) {
        sendPageBeacon(newPath, false)
    }
})

const logout = () => {
    if (loggingOut.value) return
    loggingOut.value = true
    try {
        sessionStorage.removeItem(SSO_TRIED_KEY)
        sessionStorage.removeItem('passi_mailer_sso_tried')
    } catch {
        // ignore storage errors
    }
    const form = document.createElement('form')
    form.method = 'POST'
    form.action = '/openidc/slo'
    const input = document.createElement('input')
    input.type = 'hidden'
    input.name = 'return_url'
    input.value = '/'
    form.appendChild(input)
    document.body.appendChild(form)
    form.submit()
}

const fetchData = async () => {
    isLoggedIn.value = false
    userEmail.value = null
    smartHomeAllowed.value = false
    canManageUsers.value = false
    isAnalyticsAdmin.value = false
    try {
        const response = await fetch(API_URL)
        isLoggedIn.value = await response.json()
        if (isLoggedIn.value) {
            try {
                sessionStorage.removeItem(SSO_TRIED_KEY)
            } catch {
                // ignore storage errors
            }
            const access = await fetch('/api/smarthome/access', { cache: 'no-store', credentials: 'same-origin' })
            smartHomeAllowed.value = access.ok && (await access.json()).allowed === true
            const adminAccess = await fetch('/passiapi/api/Admin/Users?page=0', { cache: 'no-store', credentials: 'same-origin' })
            canManageUsers.value = adminAccess.ok
            const analyticsSess = await fetch('/api/analytics/session', { cache: 'no-store', credentials: 'same-origin' }).catch(() => null)
            if (analyticsSess && analyticsSess.ok) {
                const sessData = await analyticsSess.json()
                isAnalyticsAdmin.value = sessData?.isAdmin === true
                if (typeof sessData?.email === 'string' && sessData.email) {
                    userEmail.value = sessData.email
                }
            }
            if (!userEmail.value) {
                const infoRes = await fetch('/api/UserInfo', { cache: 'no-store', credentials: 'same-origin' }).catch(() => null)
                if (infoRes && infoRes.ok) {
                    const claims = await infoRes.json().catch(() => [])
                    if (Array.isArray(claims)) {
                        const emailClaim = claims.find((c: { type?: string; value?: string }) =>
                            typeof c?.type === 'string' &&
                            (c.type.toLowerCase() === 'email' || c.type.toLowerCase().endsWith('/emailaddress')) &&
                            typeof c.value === 'string' && c.value
                        )
                        if (emailClaim) userEmail.value = emailClaim.value
                    }
                }
            }
        } else {
            let alreadyTried = false
            try {
                alreadyTried = sessionStorage.getItem(SSO_TRIED_KEY) === '1'
            } catch {
                alreadyTried = false
            }
            if (!alreadyTried) {
                const ssoRes = await fetch('/openidc/api/sso-status', { cache: 'no-store', credentials: 'include' }).catch(() => null)
                if (ssoRes && ssoRes.ok) {
                    const sso = await ssoRes.json().catch(() => null)
                    if (sso?.authenticated === true) {
                        try {
                            sessionStorage.setItem(SSO_TRIED_KEY, '1')
                        } catch {
                            // ignore storage errors
                        }
                        window.location.assign(loginUrl.value)
                        return
                    }
                }
            }
        }
    } catch (error) {
        console.error('Error fetching user data:', error)
    }
}

onMounted(() => {
    fetchData()
    sendPageBeacon(window.location.pathname, true)
    document.addEventListener('click', onDocumentClick)
})

onUnmounted(() => {
    document.removeEventListener('click', onDocumentClick)
})
</script>

<template>
    <div id="app">
        <header class="main-header">
            <div class="passi-eco-bar" aria-label="Passi Ecosystem">
                <div class="passi-eco-inner">
                    <div class="passi-eco-left">
                        <router-link to="/" class="passi-eco-brand" @click="closeMobileMenu">
                            <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 10a2 2 0 0 0-2 2c0 1.02-.1 2.51-.26 4"/><path d="M14 13.12c0 2.38 0 6.38-1 8.88"/><path d="M17.29 21.02c.12-.6.43-2.3.5-3.02"/><path d="M2 12a10 10 0 0 1 18-6"/><path d="M2 16h.01"/><path d="M21.8 16c.2-2 .131-5.354 0-6"/><path d="M5 19.5C5.5 18 6 15 6 12a6 6 0 0 1 .34-2"/><path d="M8.65 22c.21-.66.45-1.32.57-2"/><path d="M9 6.8a6 6 0 0 1 9 5.2v2"/></svg>
                            <span>Passi</span>
                        </router-link>
                        <nav class="passi-eco-nav" :class="{ open: ecoMobileOpen }" aria-label="Passi Services">
                            <router-link to="/" class="passi-eco-link active" aria-current="page">
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><path d="m9 12 2 2 4-4"/></svg>
                                <span>Passi</span>
                            </router-link>
                            <a href="/smart-home" class="passi-eco-link">
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m3 9 9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/><polyline points="9 22 9 12 15 12 15 22"/></svg>
                                <span>SmartHome</span>
                            </a>
                            <a href="https://finance.passi.cloud/" class="passi-eco-link">
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M19 7V4a1 1 0 0 0-1-1H5a2 2 0 0 0 0 4h15a1 1 0 0 1 1 1v4h-3a2 2 0 0 0 0 4h3a1 1 0 0 0 1-1v-2a1 1 0 0 0-1-1"/><path d="M3 5v14a2 2 0 0 0 2 2h15a1 1 0 0 0 1-1v-4"/></svg>
                                <span>Finance</span>
                            </a>
                            <a :href="webmailUrl" class="passi-eco-link">
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect width="20" height="16" x="2" y="4" rx="2"/><path d="m22 7-8.97 5.7a1.94 1.94 0 0 1-2.06 0L2 7"/></svg>
                                <span>Mail</span>
                            </a>
                            <a v-if="isAnalyticsAdmin || canManageUsers" href="/analytics" class="passi-eco-link">
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><line x1="18" y1="20" x2="18" y2="10"/><line x1="12" y1="20" x2="12" y2="4"/><line x1="6" y1="20" x2="6" y2="14"/></svg>
                                <span>Analytics</span>
                            </a>
                        </nav>
                    </div>

                    <div class="passi-eco-right">
                        <span v-if="userEmail" class="passi-eco-user">{{ userEmail }}</span>
                        <label class="visually-hidden" for="locale-selector">{{ $t('common.language') }}</label>
                        <select id="locale-selector" v-model="selectedLocale" class="passi-eco-select"
                                :aria-label="$t('accessibility.languageSelector')" @change="closeMobileMenu">
                            <option v-for="option in localeOptions" :key="option.code" :value="option.code">
                                {{ option.label }}
                            </option>
                        </select>
                        <a v-if="!isLoggedIn" class="passi-eco-auth" :href="loginUrl">
                            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M15 3h4a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2h-4"/><polyline points="10 17 15 12 10 7"/><line x1="15" y1="12" x2="3" y2="12"/></svg>
                            <span>{{ $t('navigation.login') }}</span>
                        </a>
                        <button v-else type="button" class="passi-eco-auth" :disabled="loggingOut" @click="logout">
                            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" y1="12" x2="9" y2="12"/></svg>
                            <span>{{ $t('navigation.logout') }}</span>
                        </button>
                        <button type="button" class="passi-eco-toggle" :aria-expanded="ecoMobileOpen"
                                aria-label="Toggle navigation" @click="ecoMobileOpen = !ecoMobileOpen">
                            <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><line x1="3" y1="6" x2="21" y2="6"/><line x1="3" y1="12" x2="21" y2="12"/><line x1="3" y1="18" x2="21" y2="18"/></svg>
                        </button>
                    </div>
                </div>
            </div>

            <nav ref="navbarRef" class="navbar navbar-expand-lg navbar-dark bg-dark shadow-sm sub-navbar">
                <div class="container">
                    <button ref="navbarTogglerRef" class="navbar-toggler ms-auto" type="button" data-bs-toggle="collapse"
                            data-bs-target="#navbarNav" aria-controls="navbarNav"
                            aria-expanded="false" :aria-label="$t('navigation.toggle')">
                        <span class="navbar-toggler-icon"></span>
                    </button>

                    <div ref="navbarCollapseRef" class="collapse navbar-collapse" id="navbarNav" @click="onNavMenuClick">
                        <ul class="navbar-nav me-auto">
                            <li class="nav-item">
                                <router-link to="/" class="nav-link" active-class="active">
                                    <i class="bi bi-house-door me-1"></i>{{ $t('navigation.home') }}
                                </router-link>
                            </li>
                            <li class="nav-item">
                                <router-link to="/news" class="nav-link" active-class="active">
                                    <i class="bi bi-megaphone me-1"></i>{{ $t('navigation.news') }}
                                </router-link>
                            </li>
                            <li class="nav-item dropdown d-flex align-items-center">
                                <router-link to="/products" class="nav-link pe-1" active-class="active">
                                    <i class="bi bi-box-seam me-1"></i>{{ $t('navigation.products') }}
                                </router-link>
                                <a class="nav-link dropdown-toggle dropdown-toggle-split ps-1" href="#" role="button"
                                   data-bs-toggle="dropdown" aria-expanded="false" :aria-label="$t('navigation.allProducts')">
                                </a>
                                <ul class="dropdown-menu">
                                    <li>
                                        <router-link to="/products" class="dropdown-item">
                                            <i class="bi bi-grid me-2"></i>{{ $t('navigation.allProducts') }}
                                        </router-link>
                                    </li>
                                    <li><hr class="dropdown-divider"></li>
                                    <li>
                                        <router-link to="/OAuthApps" class="dropdown-item">
                                            <i class="bi bi-fingerprint me-2"></i>{{ $t('products.items.passi.title') }}
                                        </router-link>
                                    </li>
                                    <li>
                                        <router-link to="/products/finance" class="dropdown-item">
                                            <i class="bi bi-wallet2 me-2"></i>Passi Finance
                                        </router-link>
                                    </li>
                                    <li>
                                        <a href="/smart-home" class="dropdown-item">
                                            <i class="bi bi-house-heart me-2"></i>{{ $t('navigation.smartHome') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a :href="webmailUrl" class="dropdown-item">
                                            <i class="bi bi-envelope-at me-2"></i>{{ $t('navigation.webmail') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a href="/board-games/" class="dropdown-item">
                                            <i class="bi bi-dice-5 me-2"></i>Passi Table
                                        </a>
                                    </li>
                                    <li>
                                        <a href="https://github.com/jetcar/eid-openidc" target="_blank" class="dropdown-item">
                                            <i class="bi bi-credit-card me-2"></i>{{ $t('products.items.eid.title') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a href="https://github.com/jetcar/tallinn-crashes" target="_blank" class="dropdown-item">
                                            <i class="bi bi-car-front me-2"></i>{{ $t('products.items.crashes.title') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a href="https://github.com/jetcar/streamdek" target="_blank" class="dropdown-item">
                                            <i class="bi bi-grid-3x3-gap me-2"></i>{{ $t('products.items.streamdek.title') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a href="https://github.com/jetcar/deksirip" target="_blank" class="dropdown-item">
                                            <i class="bi bi-diagram-3 me-2"></i>{{ $t('products.items.economy.title') }}
                                        </a>
                                    </li>
                                    <li>
                                        <a href="https://github.com/jetcar/charp2p" target="_blank" class="dropdown-item">
                                            <i class="bi bi-chat-dots me-2"></i>CharP2P
                                        </a>
                                    </li>
                                </ul>
                            </li>
                            <li class="nav-item" v-if="isLoggedIn">
                                <router-link to="/UserInfo" class="nav-link">
                                    <i class="bi bi-person me-1"></i>{{ $t('navigation.userInfo') }}
                                </router-link>
                            </li>
                            <li class="nav-item" v-if="isLoggedIn && smartHomeAllowed">
                                <a href="/smart-home" class="nav-link">
                                    <i class="bi bi-house-heart me-1" aria-hidden="true"></i>{{ $t('navigation.smartHome') }}
                                </a>
                            </li>
                            <li class="nav-item" v-if="isLoggedIn">
                                <router-link to="/OAuthApps" class="nav-link">
                                    <i class="bi bi-key me-1"></i>{{ $t('navigation.oauthApps') }}
                                </router-link>
                            </li>
                            <li class="nav-item" v-if="isLoggedIn && canManageUsers">
                                <router-link to="/admin/users" class="nav-link">
                                    <i class="bi bi-people me-1"></i>{{ $t('navigation.userManagement') }}
                                </router-link>
                            </li>
                        </ul>

                        <ul class="navbar-nav ms-auto">
                            <li class="nav-item">
                                <router-link to="/about" class="nav-link">
                                    <i class="bi bi-info-circle me-1"></i>{{ $t('navigation.about') }}
                                </router-link>
                            </li>
                            <li class="nav-item">
                                <router-link to="/Contacts" class="nav-link">
                                    <i class="bi bi-envelope me-1"></i>{{ $t('navigation.contact') }}
                                </router-link>
                            </li>
                            <li class="nav-item">
                                <router-link to="/PrivacyPolicy" class="nav-link">
                                    <i class="bi bi-shield-lock me-1"></i>{{ $t('navigation.privacy') }}
                                </router-link>
                            </li>
                        </ul>
                    </div>
                </div>
            </nav>
        </header>

        <main class="main-content">
            <RouterView />
        </main>

        <footer class="footer bg-dark text-white mt-5">
            <div class="container py-5">
                <div class="row">
                    <div class="col-md-4 mb-4">
                        <h5 class="mb-3">
                            <i class="bi bi-fingerprint me-2"></i>Passi
                        </h5>
                        <p class="text-muted">{{ $t('footer.description') }}</p>
                        <div class="social-links mt-3">
                            <a href="https://github.com/jetcar/passi" target="_blank" class="text-white me-3" :aria-label="$t('accessibility.github')">
                                <i class="bi bi-github" style="font-size: 1.5rem;"></i>
                            </a>
                            <a href="https://www.youtube.com/watch?v=Koe_8YcmYkU" target="_blank" class="text-white" :aria-label="$t('accessibility.youtube')">
                                <i class="bi bi-youtube" style="font-size: 1.5rem;"></i>
                            </a>
                        </div>
                    </div>
                    <div class="col-md-2 mb-4">
                        <h6 class="mb-3 text-white">{{ $t('footer.products') }}</h6>
                        <ul class="list-unstyled">
                            <li class="mb-2"><router-link to="/products" class="text-light text-decoration-none hover-link">{{ $t('navigation.allProducts') }}</router-link></li>
                            <li class="mb-2"><router-link to="/OAuthApps" class="text-light text-decoration-none hover-link">{{ $t('products.items.passi.title') }}</router-link></li>
                            <li class="mb-2"><router-link to="/products/finance" class="text-light text-decoration-none hover-link">Passi Finance</router-link></li>
                            <li class="mb-2"><a href="/smart-home" class="text-light text-decoration-none hover-link">{{ $t('navigation.smartHome') }}</a></li>
                            <li class="mb-2"><a :href="webmailUrl" class="text-light text-decoration-none hover-link">{{ $t('navigation.webmail') }}</a></li>
                            <li class="mb-2"><a href="/board-games/" class="text-light text-decoration-none hover-link">Passi Table</a></li>
                            <li class="mb-2"><a href="https://github.com/jetcar/eid-openidc" target="_blank" class="text-light text-decoration-none hover-link">{{ $t('products.items.eid.title') }}</a></li>
                            <li class="mb-2"><a href="https://github.com/jetcar/tallinn-crashes" target="_blank" class="text-light text-decoration-none hover-link">{{ $t('products.items.crashes.title') }}</a></li>
                            <li class="mb-2"><a href="https://github.com/jetcar/streamdek" target="_blank" class="text-light text-decoration-none hover-link">{{ $t('products.items.streamdek.title') }}</a></li>
                            <li class="mb-2"><a href="https://github.com/jetcar/deksirip" target="_blank" class="text-light text-decoration-none hover-link">{{ $t('products.items.economy.title') }}</a></li>
                            <li class="mb-2"><a href="https://github.com/jetcar/charp2p" target="_blank" class="text-light text-decoration-none hover-link">CharP2P</a></li>
                        </ul>
                    </div>
                    <div class="col-md-3 mb-4">
                        <h6 class="mb-3 text-white">{{ $t('footer.links') }}</h6>
                        <ul class="list-unstyled">
                            <li class="mb-2"><a href="https://github.com/jetcar/passi" target="_blank" class="text-light text-decoration-none hover-link">GitHub - Passi</a></li>
                            <li class="mb-2"><a href="https://www.youtube.com/watch?v=Koe_8YcmYkU" target="_blank" class="text-light text-decoration-none hover-link">{{ $t('footer.demoVideo') }}</a></li>
                            <li class="mb-2"><router-link to="/news" class="text-light text-decoration-none hover-link">{{ $t('navigation.news') }}</router-link></li>
                            <li class="mb-2"><router-link to="/OAuthApps" class="text-light text-decoration-none hover-link">{{ $t('footer.registerSite') }}</router-link></li>
                            <li class="mb-2"><router-link to="/Contacts" class="text-light text-decoration-none hover-link">{{ $t('navigation.contact') }}</router-link></li>
                            <li class="mb-2"><router-link to="/PrivacyPolicy" class="text-light text-decoration-none hover-link">{{ $t('navigation.privacy') }}</router-link></li>
                        </ul>
                    </div>
                    <div class="col-md-3 mb-4">
                        <h6 class="mb-3 text-white">{{ $t('footer.download') }}</h6>
                        <a href="https://play.google.com/store/apps/details?id=com.passi.cloud.passi_android" target="_blank">
                            <img src="/img/en_badge_web_generic.png" :alt="$t('common.googlePlay')" style="max-width: 150px">
                        </a>
                    </div>
                </div>
                <hr class="my-4 border-secondary">
                <div class="row">
                    <div class="col-md-6 text-center text-md-start">
                        <small class="text-muted">{{ $t('footer.copyright', { year: new Date().getFullYear() }) }}</small>
                    </div>
                    <div class="col-md-6 text-center text-md-end">
                        <small class="text-muted">{{ $t('footer.builtWith') }}</small>
                    </div>
                </div>
            </div>
        </footer>
    </div>
</template>

<style>
@import 'bootstrap/dist/css/bootstrap.min.css';
@import 'bootstrap-icons/font/bootstrap-icons.css';

* {
    margin: 0;
    padding: 0;
    box-sizing: border-box;
}

body {
    font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, 'Helvetica Neue', Arial, sans-serif;
    background-color: #f8f9fa;
}

#app {
    min-height: 100vh;
    display: flex;
    flex-direction: column;
}

.main-header {
    position: sticky;
    top: 0;
    z-index: 1050;
}

.passi-eco-bar {
    width: 100%;
    background: #181c22;
    color: #f8f9fa;
    border-bottom: 1px solid rgba(255, 255, 255, 0.08);
    box-shadow: 0 2px 10px rgba(0, 0, 0, 0.16);
    font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, 'Helvetica Neue', Arial, sans-serif;
    line-height: 1.4;
    box-sizing: border-box;
}

.passi-eco-inner {
    width: 100%;
    max-width: 1320px;
    margin: 0 auto;
    min-height: 52px;
    padding: 0.4rem 1rem;
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 0.75rem;
    flex-wrap: wrap;
    box-sizing: border-box;
}

.passi-eco-left {
    display: flex;
    align-items: center;
    gap: 1rem;
    flex-wrap: wrap;
}

.passi-eco-brand {
    display: inline-flex;
    align-items: center;
    gap: 0.45rem;
    color: #ffffff;
    text-decoration: none;
    font-weight: 700;
    font-size: 1.15rem;
    letter-spacing: -0.01em;
}

.passi-eco-nav {
    display: flex;
    align-items: center;
    gap: 0.25rem;
    flex-wrap: wrap;
}

.passi-eco-link {
    display: inline-flex;
    align-items: center;
    gap: 0.38rem;
    padding: 0.32rem 0.65rem;
    border-radius: 6px;
    color: rgba(255, 255, 255, 0.76);
    text-decoration: none;
    font-size: 0.875rem;
    font-weight: 500;
    transition: background-color 0.15s ease, color 0.15s ease;
}

.passi-eco-link:hover {
    color: #ffffff;
    background: rgba(255, 255, 255, 0.1);
}

.passi-eco-link.active {
    color: #ffffff;
    background: rgba(255, 255, 255, 0.16);
    font-weight: 600;
}

.passi-eco-right {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin-left: auto;
}

.passi-eco-user {
    font-size: 0.82rem;
    color: rgba(255, 255, 255, 0.72);
    max-width: 200px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.passi-eco-select {
    background: rgba(255, 255, 255, 0.09);
    color: #ffffff;
    border: 1px solid rgba(255, 255, 255, 0.2);
    border-radius: 6px;
    padding: 0.26rem 0.5rem;
    font-size: 0.82rem;
    min-height: 32px;
}

.passi-eco-select option {
    color: #162335;
    background: #ffffff;
}

.passi-eco-auth {
    display: inline-flex;
    align-items: center;
    gap: 0.38rem;
    min-height: 32px;
    padding: 0.26rem 0.68rem;
    border-radius: 6px;
    border: 1px solid rgba(255, 255, 255, 0.28);
    background: transparent;
    color: #ffffff;
    text-decoration: none;
    font-size: 0.82rem;
    font-weight: 500;
    cursor: pointer;
}

.passi-eco-auth:hover {
    background: rgba(255, 255, 255, 0.12);
    color: #ffffff;
}

.passi-eco-toggle {
    display: none;
    align-items: center;
    justify-content: center;
    min-height: 32px;
    padding: 0.25rem 0.5rem;
    border-radius: 6px;
    border: 1px solid rgba(255, 255, 255, 0.24);
    background: transparent;
    color: #ffffff;
    cursor: pointer;
}

@media (max-width: 991.98px) {
    .passi-eco-user {
        display: none;
    }
}

@media (max-width: 767.98px) {
    .passi-eco-toggle {
        display: inline-flex;
    }
    .passi-eco-nav {
        display: none;
        width: 100%;
        order: 3;
        padding-top: 0.35rem;
    }
    .passi-eco-nav.open {
        display: flex;
    }
    .passi-eco-left {
        width: 100%;
        justify-content: space-between;
    }
}

.sub-navbar {
    padding: 0.4rem 1rem;
    font-size: 0.92rem;
}

.nav-link {
    transition: all 0.2s ease;
    border-radius: 5px;
    margin: 0 0.15rem;
    padding: 0.38rem 0.65rem;
}

.nav-link:hover {
    background-color: rgba(255, 255, 255, 0.1);
}

.nav-link.active {
    background-color: rgba(255, 255, 255, 0.2);
    font-weight: 600;
}

.main-content {
    flex: 1;
}

.footer {
    margin-top: auto;
}

.hover-link:hover {
    color: white !important;
}

.dropdown-menu {
    border: none;
    box-shadow: 0 5px 15px rgba(0, 0, 0, 0.2);
}

.dropdown-item {
    transition: all 0.3s ease;
    padding: 0.75rem 1.5rem;
}

.dropdown-item:hover {
    background-color: #667eea;
    color: white;
}

html {
    scroll-behavior: smooth;
}
</style>
