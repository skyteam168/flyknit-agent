/**
 * 密码保管箱（docs/password-vault.md，宿主 Core/Credentials）：账号存在员工电脑上（Windows 账号加密），
 * 界面只拿得到名字、用户名、网站 / 程序，拿不到密码；AI 代填时密码也不经过模型。
 */
import { bridge } from '../../bridge'

export interface VaultItem {
  id: string
  name: string
  username: string
  sites: string[]
  apps: string[]
  autoUse: boolean
  createdAt: string
  lastUsedAt: string | null
}

export interface VaultSaveInput {
  id?: string
  name: string
  username: string
  password: string
  sites: string[]
  apps: string[]
  autoUse: boolean
}

export const loadVault = () => bridge.vault<{ enabled: boolean; items: VaultItem[] }>('list')
export const saveVault = (input: VaultSaveInput) =>
  bridge.vault<{ ok: boolean; error?: string; item?: VaultItem }>('save', { ...input })
export const deleteVault = (id: string) => bridge.vault<{ ok: boolean }>('delete', { id })

/** 一行一个或用逗号、空格隔开 */
export const splitTargets = (text: string) =>
  text
    .split(/[\s,，;；]+/)
    .map((x) => x.trim())
    .filter(Boolean)
