<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { listUsers, updateService, updateStatus } from '../admin/userAccessApi'

const { t } = useI18n()
const searchInput = ref('')
const search = ref('')
const statusFilter = ref('all')
const sortBy = ref('created')
const sortDir = ref('desc')
const page = ref(0)
const pageSize = ref(100)
const users = ref([])
const loading = ref(false)
const error = ref('')
const forbidden = ref(false)
const pending = ref(new Set())
let searchTimer

const serviceIds = ['passi', 'mailer', 'smarthome', 'finance', 'git', 'secrets', 'analytics', 'rdc', 'monitor']
const statusOptions = ['all', 'active', 'pending_confirmation', 'suspended']
const sortOptions = ['created', 'email', 'last_session']
const canGoBack = computed(() => page.value > 0)
const canGoForward = computed(() => users.value.length === pageSize.value)

watch(searchInput, value => {
    clearTimeout(searchTimer)
    searchTimer = setTimeout(() => { search.value = value.trim(); page.value = 0 }, 250)
})
watch([statusFilter, sortBy, sortDir], () => {
    if (page.value !== 0) {
        page.value = 0
        return
    }
    load()
})
watch([search, page], load)

function toggleSort(field) {
    if (sortBy.value === field) {
        sortDir.value = sortDir.value === 'asc' ? 'desc' : 'asc'
    } else {
        sortBy.value = field
        sortDir.value = field === 'email' ? 'asc' : 'desc'
    }
}

function sortIcon(field) {
    if (sortBy.value !== field) return 'bi-arrow-down-up text-muted'
    return sortDir.value === 'asc' ? 'bi-arrow-up' : 'bi-arrow-down'
}

async function load() {
    loading.value = true
    error.value = ''
    forbidden.value = false
    try {
        const result = await listUsers(page.value, search.value, {
            status: statusFilter.value,
            sort: sortBy.value,
            dir: sortDir.value,
        })
        users.value = result.items || []
        pageSize.value = result.pageSize || 100
    } catch (reason) {
        users.value = []
        forbidden.value = reason.status === 401 || reason.status === 403
        error.value = forbidden.value ? t('userManagement.forbidden') : t('userManagement.loadError')
    } finally {
        loading.value = false
    }
}

function keyFor(userId, serviceId = 'status') { return `${userId}:${serviceId}` }

async function changeStatus(user, suspended) {
    await change(keyFor(user.id), async () => {
        await updateStatus(user.id, suspended)
        user.status = suspended ? 'suspended' : (user.pendingConfirmation ? 'pending_confirmation' : 'active')
    })
}

async function changeGrant(user, serviceId, enabled) {
    await change(keyFor(user.id, serviceId), async () => {
        await updateService(user.id, serviceId, enabled)
        user.services[serviceId] = enabled
    })
}

async function change(key, action) {
    pending.value = new Set(pending.value).add(key)
    try { await action() }
    catch (reason) {
        error.value = reason.status === 401 || reason.status === 403 ? t('userManagement.forbidden') : t('userManagement.saveError')
    } finally {
        const next = new Set(pending.value)
        next.delete(key)
        pending.value = next
    }
}

function statusLabel(status) { return t(`userManagement.status.${status}`) }
function date(value) {
    if (!value) return '—'
    const parsed = new Date(value)
    return Number.isNaN(parsed.valueOf()) ? '—' : new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' }).format(parsed)
}

onMounted(load)
</script>

<template>
    <section class="container py-4 admin-users" aria-labelledby="user-management-title">
        <div class="d-flex flex-wrap justify-content-between align-items-end gap-3 mb-4">
            <div>
                <h1 id="user-management-title" class="h2 mb-1">{{ t('userManagement.title') }}</h1>
                <p class="text-muted mb-0">{{ t('userManagement.description') }}</p>
            </div>
            <div class="d-flex flex-wrap gap-2 align-items-center user-controls">
                <div class="input-group user-search">
                    <label class="input-group-text" for="user-search">{{ t('userManagement.search') }}</label>
                    <input id="user-search" v-model="searchInput" class="form-control" type="search"
                           :placeholder="t('userManagement.searchPlaceholder')" autocomplete="off">
                </div>
                <div class="input-group user-filter">
                    <label class="input-group-text" for="user-status-filter">{{ t('userManagement.statusLabel') }}</label>
                    <select id="user-status-filter" v-model="statusFilter" class="form-select">
                        <option v-for="option in statusOptions" :key="option" :value="option">
                            {{ option === 'all' ? t('userManagement.allStatuses') : statusLabel(option) }}
                        </option>
                    </select>
                </div>
                <div class="input-group user-sort">
                    <label class="input-group-text" for="user-sort-by">{{ t('userManagement.sortLabel') }}</label>
                    <select id="user-sort-by" v-model="sortBy" class="form-select">
                        <option v-for="option in sortOptions" :key="option" :value="option">
                            {{ t(`userManagement.sort.${option}`) }}
                        </option>
                    </select>
                    <button type="button" class="btn btn-outline-secondary"
                            :title="sortDir === 'asc' ? t('userManagement.sortDir.asc') : t('userManagement.sortDir.desc')"
                            :aria-label="sortDir === 'asc' ? t('userManagement.sortDir.asc') : t('userManagement.sortDir.desc')"
                            @click="sortDir = sortDir === 'asc' ? 'desc' : 'asc'">
                        <i class="bi" :class="sortDir === 'asc' ? 'bi-sort-up' : 'bi-sort-down'" aria-hidden="true"></i>
                    </button>
                </div>
            </div>
        </div>

        <div v-if="error" class="alert" :class="forbidden ? 'alert-warning' : 'alert-danger'" role="alert">
            <i class="bi" :class="forbidden ? 'bi-shield-lock' : 'bi-exclamation-triangle'" aria-hidden="true"></i>
            {{ error }} <button v-if="!forbidden" class="btn btn-sm btn-outline-secondary ms-2" @click="load">{{ t('common.retry') }}</button>
        </div>
        <div v-if="loading" class="text-center py-5" role="status"><span class="spinner-border" aria-hidden="true"></span><span class="visually-hidden">{{ t('common.loading') }}</span></div>

        <div v-else-if="!error && !users.length" class="alert alert-info">{{ t('userManagement.noUsers') }}</div>

        <div v-else-if="users.length" class="table-responsive">
            <table class="table table-hover align-middle bg-white">
                <thead class="table-light"><tr>
                    <th scope="col">
                        <button type="button" class="btn btn-link p-0 text-decoration-none text-reset fw-semibold sort-header"
                                @click="toggleSort('email')">
                            {{ t('userManagement.account') }}
                            <i class="bi ms-1" :class="sortIcon('email')" aria-hidden="true"></i>
                        </button>
                    </th>
                    <th scope="col">{{ t('userManagement.statusLabel') }}</th>
                    <th scope="col">{{ t('userManagement.device') }}</th>
                    <th scope="col">
                        <button type="button" class="btn btn-link p-0 text-decoration-none text-reset fw-semibold sort-header"
                                @click="toggleSort('last_session')">
                            {{ t('userManagement.lastSession') }}
                            <i class="bi ms-1" :class="sortIcon('last_session')" aria-hidden="true"></i>
                        </button>
                    </th>
                    <th v-for="service in serviceIds" :key="service" scope="col" class="text-center">{{ t(`userManagement.services.${service}`) }}</th>
                </tr></thead>
                <tbody>
                    <tr v-for="user in users" :key="user.id">
                        <th scope="row" class="account-cell"><span>{{ user.email }}</span><small class="d-block text-muted">#{{ user.id }} · {{ t('userManagement.registered') }} {{ date(user.createdAt) }}</small></th>
                        <td><span class="badge" :class="user.status === 'suspended' ? 'text-bg-danger' : user.status === 'pending_confirmation' ? 'text-bg-warning' : 'text-bg-success'">{{ statusLabel(user.status) }}</span>
                            <button class="btn btn-sm d-block mt-2" :class="user.status === 'suspended' ? 'btn-outline-success' : 'btn-outline-danger'"
                                    :disabled="pending.has(keyFor(user.id)) || user.status === 'pending_confirmation'"
                                    :title="user.status === 'pending_confirmation' ? t('userManagement.pendingHint') : ''"
                                    @click="changeStatus(user, user.status !== 'suspended')">
                                {{ user.status === 'suspended' ? t('userManagement.restore') : t('userManagement.suspend') }}
                            </button>
                        </td>
                        <td>{{ user.device ? `${user.device.platform || t('userManagement.deviceRegistered')} · ${date(user.device.createdAt)}` : t('userManagement.noDevice') }}</td>
                        <td>{{ user.lastSession ? `${user.lastSession.status || ''} · ${date(user.lastSession.createdAt)}` : '—' }}</td>
                        <td v-for="service in serviceIds" :key="service" class="text-center">
                            <label class="form-check form-switch d-inline-flex justify-content-center">
                                <span class="visually-hidden">{{ t('userManagement.toggleService', { service: t(`userManagement.services.${service}`), user: user.email }) }}</span>
                                <input class="form-check-input" type="checkbox" role="switch" :checked="user.services?.[service] === true"
                                       :disabled="pending.has(keyFor(user.id, service)) || user.status === 'suspended' || user.status === 'pending_confirmation'"
                                       @change="changeGrant(user, service, $event.target.checked)">
                            </label>
                        </td>
                    </tr>
                </tbody>
            </table>
        </div>

        <nav v-if="!error && users.length" class="d-flex justify-content-between align-items-center mt-3" :aria-label="t('userManagement.pagination')">
            <button class="btn btn-outline-secondary" :disabled="!canGoBack || loading" @click="page--; window.scrollTo({ top: 0, behavior: 'smooth' })">{{ t('userManagement.previous') }}</button>
            <span class="text-muted">{{ t('userManagement.page', { page: page + 1 }) }}</span>
            <button class="btn btn-outline-secondary" :disabled="!canGoForward || loading" @click="page++; window.scrollTo({ top: 0, behavior: 'smooth' })">{{ t('userManagement.next') }}</button>
        </nav>
    </section>
</template>

<style scoped>
.user-controls { max-width: 100%; }
.user-search { width: min(100%, 20rem); }
.user-filter { width: min(100%, 16rem); }
.user-sort { width: min(100%, 18rem); }
.sort-header { vertical-align: baseline; }
.account-cell { min-width: 13rem; }
td, th { white-space: nowrap; }
</style>
