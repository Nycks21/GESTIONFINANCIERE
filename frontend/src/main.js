import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import Collect from './views/Collect.vue'
import Admin from './views/Admin.vue'
import { applyTheme, fetchGlobalTheme, startThemeSynchronization } from './theme'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/admin', component: Admin },
    { path: '/evenement/:campaign', component: Collect },
    { path: '/:campaign?', component: Collect },
  ],
})

async function bootstrap() {
  try {
    applyTheme(await fetchGlobalTheme())
  } catch (error) {
    console.error('Impossible de charger le thème global; le thème clair est utilisé.', error)
    applyTheme('light')
  }
  document.documentElement.dataset.themeReady = 'true'
  createApp(App).use(router).mount('#app')
  startThemeSynchronization()
}

bootstrap()
