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
const smartHomeAllowed = ref(false)
const canManageUsers = ref(false)
const isAnalyticsAdmin = ref(false)
const loggingOut = ref(false)
const webmailUrl = '/webmail'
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

const logout = async () => {
    if (loggingOut.value) return
    loggingOut.value = true
    try {
        const ctxResp = await fetch('/api/news/context', { cache: 'no-store', credentials: 'same-origin' })
        if (ctxResp.ok) {
            const ctx = await ctxResp.json()
            if (ctx.csrfToken && ctx.csrfHeaderName) {
                await fetch('/logout', {
                    method: 'POST',
                    credentials: 'same-origin',
                    headers: { [ctx.csrfHeaderName]: ctx.csrfToken },
                })
            }
        }
    } catch (error) {
        console.error('Error logging out:', error)
    } finally {
        isLoggedIn.value = false
        smartHomeAllowed.value = false
        canManageUsers.value = false
        isAnalyticsAdmin.value = false
        window.location.assign('/')
    }
}

const fetchData = async () => {
    isLoggedIn.value = false
    smartHomeAllowed.value = false
    canManageUsers.value = false
    isAnalyticsAdmin.value = false
    try {
        const response = await fetch(API_URL)
        isLoggedIn.value = await response.json()
        if (isLoggedIn.value) {
            const access = await fetch('/api/smarthome/access', { cache: 'no-store', credentials: 'same-origin' })
            smartHomeAllowed.value = access.ok && (await access.json()).allowed === true
            const adminAccess = await fetch('/passiapi/api/Admin/Users?page=0', { cache: 'no-store', credentials: 'same-origin' })
            canManageUsers.value = adminAccess.ok
            const analyticsSess = await fetch('/api/analytics/session', { cache: 'no-store', credentials: 'same-origin' }).catch(() => null)
            if (analyticsSess && analyticsSess.ok) {
                const sessData = await analyticsSess.json()
                isAnalyticsAdmin.value = sessData?.isAdmin === true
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
            <div class="passi-eco-bar">
                <div class="container passi-eco-inner">
                    <div class="passi-eco-left">
                        <router-link to="/" class="passi-eco-brand" @click="closeMobileMenu">
                            <i class="bi bi-fingerprint" aria-hidden="true"></i>
                            <span>Passi</span>
                        </router-link>
                        <nav class="passi-eco-nav" aria-label="Passi Ecosystem">
                            <router-link to="/" class="passi-eco-link active" aria-current="page">
                                <i class="bi bi-shield-check" aria-hidden="true"></i>
                                <span>Passi</span>
                            </router-link>
                            <a href="/smart-home" class="passi-eco-link">
                                <i class="bi bi-house-heart" aria-hidden="true"></i>
                                <span>SmartHome</span>
                            </a>
                            <a href="https://finance.passi.cloud/" class="passi-eco-link">
                                <i class="bi bi-wallet2" aria-hidden="true"></i>
                                <span>Finance</span>
                            </a>
                            <a :href="webmailUrl" class="passi-eco-link">
                                <i class="bi bi-envelope-at" aria-hidden="true"></i>
                                <span>Mail</span>
                            </a>
                            <a v-if="isAnalyticsAdmin || canManageUsers" href="/analytics" class="passi-eco-link">
                                <i class="bi bi-bar-chart-line" aria-hidden="true"></i>
                                <span>Analytics</span>
                            </a>
                        </nav>
                    </div>

                    <div class="passi-eco-right">
                        <label class="visually-hidden" for="locale-selector">{{ $t('common.language') }}</label>
                        <select id="locale-selector" v-model="selectedLocale" class="passi-eco-select"
                                :aria-label="$t('accessibility.languageSelector')" @change="closeMobileMenu">
                            <option v-for="option in localeOptions" :key="option.code" :value="option.code">
                                {{ option.label }}
                            </option>
                        </select>
                        <a v-if="!isLoggedIn" class="passi-eco-auth" :href="loginUrl">
                            <i class="bi bi-box-arrow-in-right" aria-hidden="true"></i>
                            <span>{{ $t('navigation.login') }}</span>
                        </a>
                        <button v-else type="button" class="passi-eco-auth" :disabled="loggingOut" @click="logout">
                            <i class="bi bi-box-arrow-right" aria-hidden="true"></i>
                            <span>{{ $t('navigation.logout') }}</span>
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
    z-index: 1000;
}

.passi-eco-bar {
    background: #181c22;
    color: #f8f9fa;
    border-bottom: 1px solid rgba(255, 255, 255, 0.08);
}

.passi-eco-inner {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 0.75rem;
    min-height: 48px;
    padding-top: 0.35rem;
    padding-bottom: 0.35rem;
    flex-wrap: wrap;
}

.passi-eco-left {
    display: flex;
    align-items: center;
    gap: 0.9rem;
    flex-wrap: wrap;
}

.passi-eco-brand {
    display: inline-flex;
    align-items: center;
    gap: 0.4rem;
    color: #ffffff;
    text-decoration: none;
    font-weight: 700;
    font-size: 1.15rem;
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
    gap: 0.35rem;
    padding: 0.28rem 0.65rem;
    border-radius: 6px;
    color: rgba(255, 255, 255, 0.74);
    text-decoration: none;
    font-size: 0.85rem;
    font-weight: 500;
    transition: background-color 0.15s ease, color 0.15s ease;
}

.passi-eco-link:hover {
    color: #ffffff;
    background: rgba(255, 255, 255, 0.1);
}

.passi-eco-link.active {
    color: #ffffff;
    background: rgba(255, 255, 255, 0.17);
    font-weight: 600;
}

.passi-eco-right {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin-left: auto;
}

.passi-eco-select {
    background: rgba(255, 255, 255, 0.09);
    color: #ffffff;
    border: 1px solid rgba(255, 255, 255, 0.2);
    border-radius: 6px;
    padding: 0.24rem 0.48rem;
    font-size: 0.82rem;
}

.passi-eco-select option {
    color: #162335;
    background: #ffffff;
}

.passi-eco-auth {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.26rem 0.65rem;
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
