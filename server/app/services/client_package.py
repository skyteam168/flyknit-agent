"""员工端安装包（带服务器地址和安装凭证）怎么拼：Windows 安装程序 / zip、Mac 开通包（审计 P1-03 从 routers/releases 挪来）。

后台下载安装包（routers/releases）和落地页（routers/landing）都用；原来落地页直接 import 发布路由里的私有函数。
"""

from __future__ import annotations

import json
import logging
import plistlib
import shutil
import zipfile
from datetime import datetime, timezone
from pathlib import Path

import anyio
from fastapi import HTTPException, status
from fastapi.responses import FileResponse
from starlette.background import BackgroundTask

from ..crypto import new_token
from ..models import ClientRelease
from . import versions
from .release_store import SETUP_EXE, release_dir, release_path

log = logging.getLogger("flyknit.releases")


#: 安装包里的开通文件，放在 FlyknitBuddy.exe 旁边。客户端首次启动读它，员工只需要点「登录」
PROVISION_FILE = "flyknit.provision.json"
_MAIN_EXE = "flyknitbuddy.exe"


#: 安装程序结尾的标记。和 Flyknit.Setup/Payload.cs 里的保持一致
SETUP_MAGIC = b"FLYKNIT-SETUP-01"


def setup_trailer(offset: int, length: int) -> bytes:
    """32 字节：16 字节标记 + zip 起始位置 + zip 长度（各 8 字节小端）。"""
    return SETUP_MAGIC + offset.to_bytes(8, "little") + length.to_bytes(8, "little")


def _built_version(path: Path) -> str | None:
    """
    zip 里主程序编译时写进去的版本号（从 FlyknitBuddy.deps.json 里读：dotnet publish 会把
    项目自己记成「FlyknitBuddy/版本号」）。读不出来（老包、不是 zip、手工拼的）返回 None，不拦。
    """
    try:
        with zipfile.ZipFile(path) as zf:
            folder = _exe_folder(zf)
            if folder is None:
                return None
            name = next((n for n in zf.namelist()
                         if n.replace("\\", "/").lower() == (folder + "FlyknitBuddy.deps.json").lower()), None)
            if name is None:
                return None
            deps = json.loads(zf.read(name).decode("utf-8-sig"))
    except (zipfile.BadZipFile, OSError, ValueError, UnicodeDecodeError):
        return None
    for key in (deps.get("libraries") or {}) if isinstance(deps, dict) else ():
        lib, _, ver = key.partition("/")
        if lib.lower() == "flyknitbuddy" and ver:
            return ver
    return None


_MAC_PLIST = "flyknitbuddy.app/contents/info.plist"


def _check_mac_zip(path: Path, version: str) -> None:
    """
    Mac 包：zip 里要有 FlyknitBuddy.app（根上或套一层文件夹），里面 Info.plist 的版本号要和填的一样
    （员工端报的版本号就是它，对不上会反复下载）。打包见 client/src/Flyknit.Mac/publish-mac.sh。
    """
    try:
        with zipfile.ZipFile(path) as zf:
            name = next((n for n in zf.namelist()
                         if n.replace("\\", "/").lower().endswith(_MAC_PLIST)
                         and n.replace("\\", "/").lower().count("/") <= 3), None)
            if name is None:
                raise HTTPException(status.HTTP_400_BAD_REQUEST,
                                    "zip 里没有 FlyknitBuddy.app。Mac 版要上传 publish-mac.sh 打出来的 FlyknitBuddy-版本号-芯片.zip")
            info = plistlib.loads(zf.read(name))
    except (zipfile.BadZipFile, OSError, plistlib.InvalidFileException, ValueError):
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "读不了 zip 里 FlyknitBuddy.app 的 Info.plist") from None
    built = str(info.get("CFBundleShortVersionString") or "") if isinstance(info, dict) else ""
    if not built or versions.compare(built, version) != 0:
        raise HTTPException(
            status.HTTP_400_BAD_REQUEST,
            f"zip 里的程序版本是 {built or '（没写）'}，和填写的 {version} 对不上。"
            f"打包时带上版本号：publish-mac.sh {version.lstrip('vV')}，或者把这里的版本号改成 {built}",
        )


def _exe_folder(zf: zipfile.ZipFile) -> str | None:
    """zip 里 FlyknitBuddy.exe 所在的目录（可能在根目录，也可能套了一层文件夹）。没有就返回 None。"""
    for name in zf.namelist():
        if name.replace("\\", "/").rsplit("/", 1)[-1].lower() == _MAIN_EXE:
            return name.replace("\\", "/").rsplit("/", 1)[0] + "/" if "/" in name.replace("\\", "/") else ""
    return None


def _package_stub(latest: ClientRelease, fmt: str) -> tuple[str, bytes | None]:
    """
    检查发布的 zip 能不能做成安装包，返回（程序所在的文件夹, 安装程序外壳）。zip 格式外壳是 None。
    先确认能做成，再发凭证：做不成就别留一张没人用的凭证。
    """
    try:
        with zipfile.ZipFile(release_path(latest)) as zf:
            folder = _exe_folder(zf)
            if folder is None:
                raise HTTPException(status.HTTP_400_BAD_REQUEST, f"版本 {latest.version} 的 zip 里找不到 FlyknitBuddy.exe")
            if fmt != "exe":
                return folder, None
            name = next((n for n in zf.namelist() if n.replace("\\", "/").lower() == (folder + SETUP_EXE).lower()), None)
            if name is None:
                raise HTTPException(
                    status.HTTP_400_BAD_REQUEST,
                    f"版本 {latest.version} 的包里没有安装程序（{SETUP_EXE}）。用新版 publish-client.ps1 重新打包上传，或者先选 zip",
                )
            return folder, zf.read(name)
    except zipfile.BadZipFile as exc:
        raise HTTPException(
            status.HTTP_500_INTERNAL_SERVER_ERROR, f"版本 {latest.version} 的安装包文件已损坏，请重新上传这个版本"
        ) from exc


async def _build_package(latest: ClientRelease, folder: str, stub: bytes | None, provision: dict, dest: Path) -> None:
    """
    把发布的 zip 加上 flyknit.provision.json 做成安装包，写到 dest。
    stub 不为空时做成安装程序：外壳 + zip + 结尾 32 字节的标记（记着 zip 从哪开始、多长），外壳运行时从自己身上读出 zip。
    """
    # 复制一份再追加一个文件：不用把 100 多 MB 重新压一遍
    out = release_dir() / f".package-{new_token()[:16]}.zip"
    # 一百多 MB 的复制放到线程里，别把整个服务的事件循环卡住
    await anyio.to_thread.run_sync(shutil.copyfile, release_path(latest), out)
    try:
        try:
            with zipfile.ZipFile(out, "a", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr(folder + PROVISION_FILE, json.dumps(provision, ensure_ascii=False, indent=2))
        except (zipfile.BadZipFile, OSError) as exc:
            raise HTTPException(status.HTTP_500_INTERNAL_SERVER_ERROR, "生成安装包失败，请重新上传这个版本后再试") from exc
        if stub is None:
            out.replace(dest)
            return

        def build_exe() -> None:
            with dest.open("wb") as dst:
                dst.write(stub)
                with out.open("rb") as src:
                    shutil.copyfileobj(src, dst, 1024 * 1024)
                dst.write(setup_trailer(len(stub), out.stat().st_size))

        await anyio.to_thread.run_sync(build_exe)
    finally:
        out.unlink(missing_ok=True)


def _package_response(path: Path, version: str, fmt: str, *, delete_after: bool) -> FileResponse:
    background = BackgroundTask(path.unlink, missing_ok=True) if delete_after else None
    if fmt == "exe":
        return FileResponse(path, media_type="application/vnd.microsoft.portable-executable",
                            filename=f"FlyknitBuddy-Setup-{version}.exe", background=background)
    return FileResponse(path, media_type="application/zip", filename=f"FlyknitBuddy-{version}.zip", background=background)


#: Mac 开通包里和 FlyknitBuddy.app 放在一起的开通文件。Mac 程序包里不能塞文件（一改签名就坏），
#: 所以放在旁边，员工双击它（.flyknit 由员工端在 Info.plist 里认领），员工端把内容存进自己的数据目录后登录
MAC_PROVISION_FILE = "双击开通.flyknit"


def mac_app_folder(latest: ClientRelease) -> str:
    """Mac 版 zip 里 FlyknitBuddy.app 所在的文件夹（.app 可能在根上，也可能套了一层），开通文件放在它旁边。"""
    try:
        with zipfile.ZipFile(release_path(latest)) as zf:
            folder = next((n.replace("\\", "/")[: n.replace("\\", "/").lower().index("flyknitbuddy.app/")]
                           for n in zf.namelist() if "flyknitbuddy.app/" in n.replace("\\", "/").lower()), None)
    except zipfile.BadZipFile as exc:
        raise HTTPException(status.HTTP_500_INTERNAL_SERVER_ERROR, f"版本 {latest.version} 的安装包文件已损坏，请重新上传这个版本") from exc
    if folder is None:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"版本 {latest.version} 的 zip 里找不到 FlyknitBuddy.app")
    return folder


async def build_mac_package(latest: ClientRelease, folder: str, provision: dict, out: Path) -> None:
    """原样复制 Mac 版 zip，在 .app 旁边追加「双击开通.flyknit」。.app 里一个字节都不动（签名不坏）。"""
    await anyio.to_thread.run_sync(shutil.copyfile, release_path(latest), out)
    try:
        with zipfile.ZipFile(out, "a", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr(folder + MAC_PROVISION_FILE, json.dumps(provision, ensure_ascii=False, indent=2))
    except (zipfile.BadZipFile, OSError) as exc:
        out.unlink(missing_ok=True)
        raise HTTPException(status.HTTP_500_INTERNAL_SERVER_ERROR, "生成开通包失败，请重新上传这个版本后再试") from exc


def _provision(server_url: str, token: str, label: str, version: str) -> dict:
    return {
        "server_url": server_url,
        "ticket": token,
        "label": label,
        "version": version,
        "issued_at": datetime.now(timezone.utc).isoformat(),
    }
