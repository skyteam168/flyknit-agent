/**
 * 底座自带的整页（components/ 下的）。功能模块的页面在各自的 features/<功能>/store.ts 里登记。
 */
import { registerPage } from './pages'

registerPage('library', () => import('./components/LibraryPage.vue'))
registerPage('experts', () => import('./components/ExpertsPage.vue'))
registerPage('tasks', () => import('./components/TasksPage.vue'))
registerPage('plugins', () => import('./components/PluginsPage.vue'))
registerPage('connectors', () => import('./components/ConnectorsPage.vue'), { use: 'text' })
registerPage('skills', () => import('./components/SkillsPage.vue'), { use: 'skill' })
registerPage('schedules', () => import('./components/SchedulesPage.vue'))
