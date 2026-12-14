import { createRouter, createWebHistory } from 'vue-router'

const router = createRouter({
    history: createWebHistory(import.meta.env.BASE_URL),
    routes: [
        {
            path: '/smart-home',
            name: 'SmartHome',
            component: () => import('../views/SmartHomeView.vue')
        },
        {
            path: '/',
            name: 'Home',
            component: () => import('../views/HomeView.vue')
        },
        {
            path: '/news',
            name: 'News',
            component: () => import('../views/NewsList.vue')
        },
        {
            // Must precede /news/:slug
            path: '/news/admin',
            name: 'NewsAdmin',
            component: () => import('../views/NewsAdmin.vue')
        },
        {
            path: '/news/:slug',
            name: 'NewsPost',
            component: () => import('../views/NewsPost.vue')
        },
        {
            path: '/products',
            name: 'Products',
            component: () => import('../views/ProductsView.vue')
        },
        {
            path: '/products/finance',
            name: 'Finance',
            component: () => import('../views/FinanceView.vue')
        },
        {
            path: '/about',
            name: 'About',
            component: () => import('../views/AboutView.vue')
        },
        {
            path: '/PrivacyPolicy',
            name: 'PrivacyPolicy',
            component: () => import('../views/PrivacyPolicy.vue')
        },
        {
            path: '/Contacts',
            name: 'Contacts',
            component: () => import('../views/Contacts.vue')
        },
        {
            path: '/UserInfo',
            name: 'UserInfo',
            component: () => import('../views/UserInfo.vue')
        },
        {
            path: '/admin/users',
            name: 'AdminUsers',
            component: () => import('../views/AdminUsers.vue')
        },
        {
            path: '/OAuthApps',
            name: 'OAuthApps',
            component: () => import('../views/OAuthApps.vue')
        },
        {
            path: '/Home/RegisterApp',
            redirect: '/OAuthApps'
        },
    ]
})

export default router
