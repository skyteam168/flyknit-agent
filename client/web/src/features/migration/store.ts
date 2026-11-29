/**
 * 换电脑的迁移包（宿主 Core/Migration，docs/data-migration.md）：设置 →「数据」里导出、导入。
 * 迁移包是员工自己拷来拷去的加密文件，不经过服务器；IT 在安全中心打开「数据迁移」才能用。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { loadSchedules, loadWorkspaces, refreshList, toast } from '../../store'
import { loadProjects } from '../projects/store'

export interface MigrationHistoryEntry {
  at: string
  fromMachine: string
  exportedAt: string
  file: string
  conversations: number
  messages: number
  schedules: number
  projects: number
  workspaces: number
  memories: number
  skipped: number
}

export const migration = reactive<{ loaded: boolean; allowed: boolean; history: MigrationHistoryEntry[]; busy: '' | 'export' | 'import' }>({
  loaded: false,
  allowed: false,
  history: [],
  busy: '',
})

export async function loadMigration() {
  try {
    const r = await bridge.migrationStatus()
    migration.allowed = r.allowed
    migration.history = r.history
  } catch {
    migration.allowed = false // 旧版宿主没有
  }
  migration.loaded = true
}

/** 导出：返回结果给界面显示；取消、失败返回 null（失败会提示） */
export async function exportPackage(password: string, memory: boolean) {
  migration.busy = 'export'
  try {
    const r = await bridge.migrationExport(password, memory)
    if (!r.ok) {
      if (r.message) toast(r.message)
      return null
    }
    return r
  } catch (e) {
    toast(String((e as Error)?.message ?? e))
    return null
  } finally {
    migration.busy = ''
  }
}

export async function importPackage(password: string) {
  migration.busy = 'import'
  try {
    const r = await bridge.migrationImport(password)
    if (!r.ok) {
      if (r.message) toast(r.message)
      return null
    }
    // 导进来的对话、定时任务、项目、工作区马上能看到
    await Promise.all([refreshList(), loadSchedules(), loadProjects(), loadWorkspaces(), loadMigration()])
    return r.result ?? null
  } catch (e) {
    toast(String((e as Error)?.message ?? e))
    return null
  } finally {
    migration.busy = ''
  }
}
