<script setup lang="ts">
import { computed, ref } from 'vue'

type Category = 'all' | 'services' | 'openSource' | 'research'
type Action = {
  href: string
  labelKey: string
  icon: string
  className: string
  route?: boolean
  sameTab?: boolean
}
type Product = {
  key: string
  categories: Exclude<Category, 'all'>[]
  icon: string
  iconClass: string
  badgeKey: string
  badgeClass: string
  featureClass: string
  actions: Action[]
  extra?: 'demo' | 'star'
  playStore?: boolean
  warning?: boolean
}

const activeFilter = ref<Category>('all')

const products: Product[] = [
  // Pin test releases explicitly: GitHub's /latest excludes prereleases.
  {
    key: 'katanaChrome',
    categories: ['research'],
    icon: 'bi-browser-chrome',
    iconClass: '',
    badgeKey: 'inDevelopment',
    badgeClass: 'bg-warning text-dark',
    featureClass: 'text-primary',
    warning: true,
    actions: [
      { href: 'https://github.com/jetcar/katana-chrome/releases/tag/v0.1.0-test', labelKey: 'common.download', icon: 'bi-download', className: 'btn-primary' },
      { href: 'https://github.com/jetcar/katana-chrome#readme', labelKey: 'common.documentation', icon: 'bi-book', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'katanaAndroid',
    categories: ['research'],
    icon: 'bi-android2',
    iconClass: 'bg-finance',
    badgeKey: 'inDevelopment',
    badgeClass: 'bg-warning text-dark',
    featureClass: 'text-success',
    warning: true,
    actions: [
      { href: 'https://github.com/jetcar/katana-android/releases/tag/v10-test', labelKey: 'common.download', icon: 'bi-download', className: 'btn-success' },
      { href: 'https://github.com/jetcar/katana-android#readme', labelKey: 'common.documentation', icon: 'bi-book', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'passi',
    categories: ['services', 'openSource'],
    icon: 'bi-fingerprint',
    iconClass: '',
    badgeKey: 'openSource',
    badgeClass: 'bg-success',
    featureClass: 'text-success',
    actions: [
      { href: '/OAuthApps', labelKey: 'products.registerWebsite', icon: 'bi-tools', className: 'btn-primary', route: true },
      { href: 'https://github.com/jetcar/passi', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-outline-secondary' },
    ],
    extra: 'demo',
    playStore: true,
  },
  {
    key: 'finance',
    categories: ['services'],
    icon: 'bi-wallet2',
    iconClass: 'bg-finance',
    badgeKey: 'personalFinance',
    badgeClass: 'bg-success',
    featureClass: 'text-success',
    actions: [
      { href: '/products/finance', labelKey: 'products.items.finance.learnMore', icon: 'bi-info-circle', className: 'btn-success', route: true },
      { href: 'https://finance.passi.cloud/', labelKey: 'products.items.finance.open', icon: 'bi-box-arrow-up-right', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'smarthome',
    categories: ['services', 'openSource'],
    icon: 'bi-house-heart-fill',
    iconClass: 'bg-smarthome',
    badgeKey: 'cloudService',
    badgeClass: 'bg-primary',
    featureClass: 'text-primary',
    actions: [
      { href: '/smart-home', labelKey: 'products.items.smarthome.open', icon: 'bi-house-heart', className: 'btn-primary', route: true },
      { href: 'https://github.com/jetcar/xiaomi-local-home', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'mail',
    categories: ['services'],
    icon: 'bi-envelope-at-fill',
    iconClass: 'bg-mail',
    badgeKey: 'cloudService',
    badgeClass: 'bg-info text-dark',
    featureClass: 'text-info',
    actions: [
      { href: '/mailler', labelKey: 'products.items.mail.open', icon: 'bi-envelope-open', className: 'btn-info text-white', sameTab: true },
      { href: 'https://github.com/jetcar/passi', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'table',
    categories: ['services', 'research'],
    icon: 'bi-dice-5-fill',
    iconClass: 'bg-table',
    badgeKey: 'inDevelopment',
    badgeClass: 'bg-warning text-dark',
    featureClass: 'text-warning',
    actions: [
      { href: '/board-games/', labelKey: 'products.items.table.open', icon: 'bi-dice-5', className: 'btn-dark', sameTab: true },
    ],
  },
  {
    key: 'eid',
    categories: ['openSource'],
    icon: 'bi-credit-card-2-front-fill',
    iconClass: 'bg-info',
    badgeKey: 'openSource',
    badgeClass: 'bg-info',
    featureClass: 'text-info',
    actions: [
      { href: 'https://github.com/jetcar/eid-openidc', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-info text-white' },
      { href: 'https://github.com/jetcar/eid-openidc#readme', labelKey: 'common.documentation', icon: 'bi-book', className: 'btn-outline-secondary' },
    ],
    extra: 'star',
  },
  {
    key: 'crashes',
    categories: ['openSource'],
    icon: 'bi-car-front-fill',
    iconClass: 'bg-crashes',
    badgeKey: 'openData',
    badgeClass: 'bg-danger',
    featureClass: 'text-danger',
    actions: [
      { href: 'https://github.com/jetcar/tallinn-crashes', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-danger' },
      { href: 'https://github.com/jetcar/tallinn-crashes/blob/main/REPORT.md', labelKey: 'common.report', icon: 'bi-bar-chart', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'streamdek',
    categories: ['openSource'],
    icon: 'bi-grid-3x3-gap-fill',
    iconClass: 'bg-streamdek',
    badgeKey: 'openSource',
    badgeClass: 'bg-primary',
    featureClass: 'text-primary',
    actions: [
      { href: 'https://github.com/jetcar/streamdek', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-primary' },
      { href: 'https://github.com/jetcar/streamdek/releases/latest', labelKey: 'common.download', icon: 'bi-download', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'economy',
    categories: ['research'],
    icon: 'bi-diagram-3-fill',
    iconClass: 'bg-economy',
    badgeKey: 'openResearch',
    badgeClass: 'bg-success',
    featureClass: 'text-success',
    actions: [
      { href: 'https://github.com/jetcar/deksirip', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-success' },
      { href: 'https://github.com/jetcar/deksirip/blob/main/README.en.md', labelKey: 'products.readConcept', icon: 'bi-book', className: 'btn-outline-secondary' },
    ],
  },
  {
    key: 'charp2p',
    categories: ['openSource', 'research'],
    icon: 'bi-chat-dots-fill',
    iconClass: 'bg-table',
    badgeKey: 'inDevelopment',
    badgeClass: 'bg-warning text-dark',
    featureClass: 'text-warning',
    actions: [
      { href: 'https://github.com/jetcar/charp2p', labelKey: 'common.viewGithub', icon: 'bi-github', className: 'btn-warning' },
      { href: 'https://github.com/jetcar/charp2p#readme', labelKey: 'common.documentation', icon: 'bi-book', className: 'btn-outline-secondary' },
    ],
  },
]

const filterOptions: { key: Category; labelKey: string }[] = [
  { key: 'all', labelKey: 'products.filters.all' },
  { key: 'services', labelKey: 'products.filters.services' },
  { key: 'openSource', labelKey: 'products.filters.openSource' },
  { key: 'research', labelKey: 'products.filters.research' },
]

const countFor = (category: Category) =>
  category === 'all' ? products.length : products.filter(p => p.categories.includes(category)).length

const filteredProducts = computed(() =>
  activeFilter.value === 'all'
    ? products
    : products.filter(p => p.categories.includes(activeFilter.value as Exclude<Category, 'all'>))
)

const featureKeys = (product: Product) => Array.from({ length: 5 }, (_, index) => `products.items.${product.key}.feature${index + 1}`)
</script>

<template>
  <div class="products-page">
    <section class="products-header text-white py-5">
      <div class="container text-center">
        <h1 class="display-4 fw-bold mb-3">{{ $t('products.title') }}</h1>
        <p class="lead mb-4">{{ $t('products.subtitle') }}</p>
        <div class="d-flex justify-content-center gap-2 flex-wrap">
          <button
            v-for="option in filterOptions"
            :key="option.key"
            type="button"
            class="btn filter-pill"
            :class="activeFilter === option.key ? 'btn-light text-dark fw-semibold' : 'btn-outline-light'"
            @click="activeFilter = option.key"
          >
            {{ $t(option.labelKey) }}
            <span class="badge ms-1" :class="activeFilter === option.key ? 'bg-dark text-white' : 'bg-light text-dark'">
              {{ countFor(option.key) }}
            </span>
          </button>
        </div>
      </div>
    </section>

    <section class="products-section py-5">
      <div class="container">
        <div class="row g-4">
          <div v-for="product in filteredProducts" :key="product.key" class="col-lg-6">
            <div class="product-card h-100">
              <div class="product-header">
                <div class="product-icon" :class="product.iconClass"><i class="bi" :class="product.icon"></i></div>
                <h3 class="product-title">{{ $t(`products.items.${product.key}.title`) }}</h3>
                <span class="badge" :class="product.badgeClass">{{ $t(`products.badges.${product.badgeKey}`) }}</span>
              </div>
              <div class="product-body">
                <p class="product-description">{{ $t(`products.items.${product.key}.description`) }}</p>
                <p v-if="product.warning" class="alert alert-warning">{{ $t(`products.items.${product.key}.warning`) }}</p>
                <div class="product-features mb-4">
                  <h5>{{ $t('products.keyFeatures') }}</h5>
                  <ul>
                    <li v-for="key in featureKeys(product)" :key="key">
                      <i class="bi bi-check-circle-fill" :class="product.featureClass"></i>{{ $t(key) }}
                    </li>
                  </ul>
                </div>
                <div class="product-actions">
                  <template v-for="action in product.actions" :key="action.href">
                    <router-link v-if="action.route" :to="action.href" class="btn" :class="action.className">
                      <i class="bi me-2" :class="action.icon"></i>{{ $t(action.labelKey) }}
                    </router-link>
                    <a v-else-if="action.sameTab" :href="action.href" class="btn" :class="action.className">
                      <i class="bi me-2" :class="action.icon"></i>{{ $t(action.labelKey) }}
                    </a>
                    <a v-else :href="action.href" target="_blank" rel="noopener noreferrer" class="btn" :class="action.className">
                      <i class="bi me-2" :class="action.icon"></i>{{ $t(action.labelKey) }}
                    </a>
                  </template>
                </div>
                <div class="product-tech-stack mt-4">
                  <small class="text-muted">{{ $t(`products.items.${product.key}.tech`) }}</small>
                </div>
                <div v-if="product.extra === 'demo'" class="mt-3">
                  <a href="https://www.youtube.com/watch?v=Koe_8YcmYkU" target="_blank" rel="noopener noreferrer" class="text-decoration-none">
                    <i class="bi bi-play-circle-fill text-danger"></i><span class="text-muted ms-1">{{ $t('products.watchDemoVideo') }}</span>
                  </a>
                </div>
                <div v-if="product.extra === 'star'" class="mt-3">
                  <a href="https://github.com/jetcar/eid-openidc" target="_blank" rel="noopener noreferrer" class="text-decoration-none">
                    <i class="bi bi-star-fill text-warning"></i><span class="text-muted ms-1">{{ $t('products.starGithub') }}</span>
                  </a>
                </div>
                <div v-if="product.playStore" class="mt-3">
                  <a href="https://play.google.com/store/apps/details?id=com.passi.cloud.passi_android" target="_blank" rel="noopener noreferrer">
                    <img src="/img/en_badge_web_generic.png" :alt="$t('common.googlePlay')" style="max-width: 150px">
                  </a>
                </div>
              </div>
            </div>
          </div>
        </div>

        <div class="row mt-5">
          <div class="col-12">
            <div class="info-box p-4 bg-light rounded">
              <h4 class="mb-3"><i class="bi bi-info-circle-fill text-primary me-2"></i>{{ $t('products.infoTitle') }}</h4>
              <p class="mb-0">{{ $t('products.infoText') }}</p>
            </div>
          </div>
        </div>
      </div>
    </section>
  </div>
</template>

<style scoped>
.products-header {
  padding: 60px 0;
  background: linear-gradient(135deg, #667eea 0%, #764ba2 100%);
  color: #ffffff;
}
.products-header .lead { color: rgba(255, 255, 255, 0.92); }
.filter-pill {
  border-radius: 999px;
  border: 2px solid rgba(255, 255, 255, 0.85);
  transition: all 0.2s ease;
}
.filter-pill.btn-outline-light {
  color: #ffffff;
  background: rgba(255, 255, 255, 0.14);
}
.filter-pill.btn-outline-light:hover,
.filter-pill.btn-outline-light:focus-visible {
  color: #2d3748;
  background: #ffffff;
  border-color: #ffffff;
}
.filter-pill.btn-light {
  color: #2d3748;
  background: #ffffff;
  border-color: #ffffff;
  box-shadow: 0 6px 18px rgba(0, 0, 0, 0.16);
}
.products-section { padding: 60px 0; }
.product-card { background: white; border-radius: 20px; box-shadow: 0 10px 30px rgba(0,0,0,.1); overflow: hidden; transition: transform .3s ease, box-shadow .3s ease; }
.product-card:hover { transform: translateY(-6px); box-shadow: 0 20px 40px rgba(0,0,0,.15); }
.product-header { padding: 2rem; background: linear-gradient(135deg, #f5f7fa 0%, #c3cfe2 100%); position: relative; }
.product-icon { width: 80px; height: 80px; background: linear-gradient(135deg, #667eea 0%, #764ba2 100%); border-radius: 20px; display: flex; align-items: center; justify-content: center; margin-bottom: 1rem; box-shadow: 0 5px 15px rgba(102,126,234,.3); }
.product-icon.bg-info { background: linear-gradient(135deg, #0dcaf0 0%, #0a7ea3 100%); }
.product-icon.bg-finance { background: linear-gradient(135deg, #20c997 0%, #198754 100%); }
.product-icon.bg-smarthome { background: linear-gradient(135deg, #0d6efd 0%, #0a58ca 100%); }
.product-icon.bg-mail { background: linear-gradient(135deg, #0dcaf0 0%, #2563eb 100%); }
.product-icon.bg-table { background: linear-gradient(135deg, #f59e0b 0%, #d97706 100%); }
.product-icon.bg-crashes { background: linear-gradient(135deg, #ef4444 0%, #b91c1c 100%); }
.product-icon.bg-economy { background: linear-gradient(135deg, #10b981 0%, #047857 100%); }
.product-icon.bg-streamdek { background: linear-gradient(135deg, #2563eb 0%, #7c3aed 100%); }
.product-icon i { font-size: 2.5rem; color: white; }
.product-title { font-size: 1.75rem; font-weight: bold; margin-bottom: .5rem; color: #2d3748; }
.product-body { padding: 2rem; }
.product-description { color: #4a5568; font-size: 1.05rem; line-height: 1.7; margin-bottom: 1.5rem; }
.product-features ul { list-style: none; padding: 0; }
.product-features li { padding: .5rem 0; color: #4a5568; }
.product-features i { margin-right: .5rem; }
.product-actions { display: flex; gap: 1rem; flex-wrap: wrap; }
.product-actions .btn { flex: 1; min-width: 150px; }
.product-tech-stack { padding-top: 1rem; border-top: 1px solid #e2e8f0; }
.info-box { border-left: 4px solid #667eea; }
@media (max-width: 768px) { .product-actions { flex-direction: column; } .product-actions .btn { width: 100%; } }
</style>
