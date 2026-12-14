const API_URL = '/passiapi/api/Admin/Users'

let csrfToken = ''

async function request(path = '', options = {}) {
    const headers = new Headers(options.headers || {})
    if (options.body !== undefined) headers.set('Content-Type', 'application/json')
    if (options.method && options.method !== 'GET') {
        if (!csrfToken) await listUsers()
        headers.set('X-Passi-Admin-CSRF', csrfToken)
    }

    const response = await fetch(`${API_URL}${path}`, {
        ...options,
        headers,
        credentials: 'same-origin',
        cache: 'no-store',
    })
    const suppliedToken = response.headers.get('X-Passi-Admin-CSRF')
    if (suppliedToken) csrfToken = suppliedToken

    let data = null
    const text = await response.text()
    try { data = text ? JSON.parse(text) : null } catch { /* use a status-based message below */ }
    if (!response.ok) {
        const error = new Error(data?.error || `Request failed (${response.status})`)
        error.status = response.status
        throw error
    }
    return data
}

export async function listUsers(page = 0, search = '', options = {}) {
    const query = new URLSearchParams({ page: String(page) })
    if (search.trim()) query.set('search', search.trim())
    if (options.status && options.status !== 'all') query.set('status', options.status)
    if (options.sort) query.set('sort', options.sort)
    if (options.dir) query.set('dir', options.dir)
    return request(`?${query}`)
}

export function updateStatus(userId, suspended) {
    return request(`/${encodeURIComponent(userId)}/status`, {
        method: 'PUT', body: JSON.stringify({ suspended }),
    })
}

export function updateService(userId, serviceId, enabled) {
    return request(`/${encodeURIComponent(userId)}/services/${encodeURIComponent(serviceId)}`, {
        method: 'PUT', body: JSON.stringify({ enabled }),
    })
}
