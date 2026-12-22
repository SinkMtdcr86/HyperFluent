use crate::{
    adapter::{Component, Profile},
    installer::{Archive, Installer},
};
use anyhow::{Context, Result, ensure};
use sevenz_rust2::{Archive as SevenZArchive, ArchiveEntry, BlockDecoder, Password};
use std::collections::HashSet;
use std::fs::{self, File};
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::num::NonZeroUsize;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component as PathComponent, Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;

pub fn system_directory() -> Result<PathBuf> {
    let mut directory = [0u16; 260];
    let length = unsafe { GetSystemDirectoryW(directory.as_mut_ptr(), directory.len() as u32) };
    ensure!(
        length > 0 && length < directory.len() as u32,
        "无法定位 System32"
    );
    Ok(PathBuf::from(String::from_utf16(
        &directory[..length as usize],
    )?))
}

struct SectionReader<'a> {
    inner: &'a mut File,
    start: u64,
    end: u64,
    pos: u64,
}

impl<'a> SectionReader<'a> {
    fn new(inner: &'a mut File, start: u64, size: u64) -> Result<Self> {
        let end = start.checked_add(size).context("归档边界溢出")?;
        ensure!(inner.metadata()?.len() >= end, "归档截断");
        inner.seek(SeekFrom::Start(start))?;
        Ok(Self {
            inner,
            start,
            end,
            pos: start,
        })
    }
}

impl Read for SectionReader<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.pos >= self.end {
            return Ok(0);
        }
        let max = (self.end - self.pos).min(buf.len() as u64) as usize;
        let read = self.inner.read(&mut buf[..max])?;
        self.pos += read as u64;
        Ok(read)
    }
}

impl Seek for SectionReader<'_> {
    fn seek(&mut self, pos: SeekFrom) -> io::Result<u64> {
        let target = match pos {
            SeekFrom::Start(offset) => i128::from(self.start) + i128::from(offset),
            SeekFrom::End(offset) => i128::from(self.end) + i128::from(offset),
            SeekFrom::Current(offset) => i128::from(self.pos) + i128::from(offset),
        };
        if target < i128::from(self.start) || target > i128::from(u64::MAX) {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "invalid seek position",
            ));
        }
        let target = target as u64;
        self.inner.seek(SeekFrom::Start(target))?;
        self.pos = target;
        Ok(self.pos - self.start)
    }
}

fn normalize_member(name: &str) -> String {
    let normalized = name.replace('\\', "/");
    normalized
        .strip_prefix("./")
        .unwrap_or(&normalized)
        .to_owned()
}

fn entry_target(destination: &Path, entry: &ArchiveEntry) -> Result<PathBuf> {
    ensure!(
        !entry.has_windows_attributes || entry.windows_attributes & FILE_ATTRIBUTE_REPARSE_POINT == 0,
        "归档包含重解析点 {}",
        entry.name()
    );
    let normalized = entry.name().replace('\\', "/");
    ensure!(
        !normalized.contains('\0') && !normalized.starts_with('/'),
        "归档路径无效 {}",
        entry.name()
    );
    let mut target = destination.to_path_buf();
    let mut has_normal = false;
    for component in Path::new(&normalized).components() {
        match component {
            PathComponent::Normal(part) => {
                target.push(part);
                has_normal = true;
            }
            PathComponent::CurDir => {}
            PathComponent::ParentDir | PathComponent::RootDir | PathComponent::Prefix(_) => {
                anyhow::bail!("归档路径无效 {}", entry.name());
            }
        }
    }
    ensure!(has_normal || entry.is_directory, "归档路径无效 {}", entry.name());
    Ok(target)
}

fn write_entry(destination: &Path, entry: &ArchiveEntry, reader: &mut dyn Read) -> Result<()> {
    if entry.is_anti_item {
        return Ok(());
    }
    let target = entry_target(destination, entry)?;
    if entry.is_directory {
        fs::create_dir_all(&target)?;
        return Ok(());
    }
    if let Some(parent) = target.parent() {
        fs::create_dir_all(parent)?;
    }
    let mut output = File::create(&target)?;
    io::copy(reader, &mut output)?;
    Ok(())
}

pub(crate) fn unpack(
    input: &mut File,
    archive: &Archive,
    label: &str,
    destination: &Path,
    members: &[String],
) -> Result<()> {
    fs::create_dir_all(destination)?;
    let section = SectionReader::new(input, archive.offset, archive.size)?;
    let mut source = BufReader::new(section);
    let password = Password::empty();
    let parsed = SevenZArchive::read(&mut source, &password)
        .with_context(|| format!("{label} 解包失败"))?;
    let threads = std::thread::available_parallelism()
        .unwrap_or(NonZeroUsize::MIN)
        .get() as u32;
    let selective = !members.is_empty();
    let mut remaining: HashSet<String> = members.iter().map(|m| normalize_member(m)).collect();

    for (index, entry) in parsed.files.iter().enumerate() {
        if parsed.stream_map.file_block_index[index].is_some() {
            continue;
        }
        if selective {
            let name = normalize_member(entry.name());
            if !remaining.remove(&name) {
                continue;
            }
        }
        let mut empty: &[u8] = &[];
        write_entry(destination, entry, &mut empty)
            .with_context(|| format!("{label} 解包失败"))?;
    }

    for block_index in 0..parsed.blocks.len() {
        if selective && remaining.is_empty() {
            break;
        }
        let decoder = BlockDecoder::new(threads, block_index, &parsed, &password, &mut source);
        let mut needed = if selective {
            decoder
                .entries()
                .iter()
                .filter(|entry| remaining.contains(&normalize_member(entry.name())))
                .count()
        } else {
            usize::MAX
        };
        if selective && needed == 0 {
            continue;
        }
        let mut failure: Option<anyhow::Error> = None;
        let result = decoder.for_each_entries(&mut |entry, reader| {
            let matched = if selective {
                remaining.remove(&normalize_member(entry.name()))
            } else {
                true
            };
            if matched {
                if let Err(err) = write_entry(destination, entry, reader) {
                    failure = Some(err);
                    return Ok(false);
                }
                if selective {
                    needed -= 1;
                    return Ok(needed > 0);
                }
            } else if entry.has_stream && entry.size > 0 {
                io::copy(reader, &mut io::sink())?;
            }
            Ok(true)
        });
        if let Some(err) = failure {
            return Err(err).with_context(|| format!("{label} 解包失败"));
        }
        result.with_context(|| format!("{label} 解包失败"))?;
    }

    if let Some(missing) = remaining.iter().next() {
        anyhow::bail!("{label} 解包失败，缺少 {missing}");
    }
    Ok(())
}

pub fn deploy_account(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    root: &Path,
) -> Result<()> {
    ensure!(
        installer.manifest.product_version == profile.version,
        "不支持此管家版本"
    );
    crate::runtime::verify(profile, root)?;
    let target = root.join("MiService");
    let device_target = target.join("MiDeviceService");
    let account_exists = target.try_exists()?;
    ensure!(
        !account_exists || !device_target.try_exists()?,
        "账号服务目录已存在"
    );
    let staging = root.join(format!(".account-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let result = (|| -> Result<()> {
        unpack(
            input,
            installer
                .archives
                .get("dependences")
                .context("原包缺少 dependences 归档")?,
            "dep.7z",
            &staging,
            &["MiService2_Setup.exe".to_owned()],
        )?;
        let (mut setup, _) = crate::trust::open_verified(&staging.join("MiService2_Setup.exe"))?;
        let package = crate::installer::parse_service(profile.service, &mut setup)?;
        let files = staging.join("files");
        if !account_exists {
            for name in ["main", "vc2015"] {
                crate::progress::detail(match name {
                    "main" => "解压小米账号服务 MiService",
                    _ => "解压账号服务的 VC++ 运行库",
                });
                let archive = package.archives.get(name).context("账号服务缺少必要归档")?;
                unpack(&mut setup, archive, "service.7z", &files, &[])?;
            }
            for member in [
                "MiService.exe",
                "MiAccountBroker.exe",
                "MiAccount.dll",
                "Account.dll",
            ] {
                crate::trust::open_verified(&files.join(member))
                    .with_context(|| format!("账号组件验证失败 {member}"))?;
            }
        }
        let device_files = files.join("MiDeviceService");
        if let Some(archive) = package.archives.get("MiDeviceService") {
            crate::progress::detail("解压小米设备服务 MiDeviceService");
            unpack(&mut setup, archive, "MiDeviceService.7z", &device_files, &[])?;
            if let Some(vc64) = package.archives.get("vc2015_x64") {
                crate::progress::detail("解压设备服务的 VC++ 运行库");
                unpack(&mut setup, vc64, "vc2015_x64.7z", &device_files, &[])?;
            }
            for member in ["MiDeviceService.exe", "MiDeviceServiceEntry.dll"] {
                crate::trust::open_verified(&device_files.join(member))
                    .with_context(|| format!("设备服务组件验证失败 {member}"))?;
            }
        }
        if account_exists {
            ensure!(device_files.is_dir(), "账号服务包缺少 MiDeviceService 组件");
            fs::rename(device_files, device_target)?;
        } else {
            fs::rename(files, target)?;
        }
        Ok(())
    })();
    fs::remove_dir_all(&staging)?;
    result
}

pub fn deploy(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    root: &Path,
) -> Result<()> {
    ensure!(
        installer.manifest.product_version == profile.version,
        "此运行时版本仅支持清单查看"
    );
    ensure!(!root.try_exists()?, "目标版本已经存在，保留原有文件");
    let parent = root.parent().context("运行时目录无效")?;
    fs::create_dir_all(parent).context("写入 Program Files 需要管理员权限")?;
    let pending = parent.join(format!(".installing-{}", std::process::id()));
    fs::create_dir(&pending)?;
    let result = (|| -> Result<()> {
        for (name, directory) in [("main", ""), ("shellExt", "MiSmartShare")] {
            crate::progress::detail(match name {
                "main" => "解压小米管家和互联宿主",
                _ => "解压小米互传右键扩展",
            });
            let label = format!("{name}.7z");
            unpack(
                input,
                &installer.archives[name],
                &label,
                &pending.join(directory),
                &[],
            )?;
            let package = installer
                .manifest
                .packages
                .iter()
                .find(|item| item.name == name)
                .context("原包缺少必要组件")?;
            for member in &package.files {
                ensure!(
                    pending.join(directory).join(member).is_file(),
                    "解包缺少 {member}"
                );
            }
        }
        crate::progress::detail("验证解压后的核心组件签名和版本");
        crate::runtime::verify(profile, &pending)?;
        fs::rename(&pending, root).context("无法启用新运行时")?;
        Ok(())
    })();
    if result.is_err() {
        fs::remove_dir_all(&pending)
            .with_context(|| format!("无法清理未完成的部署 {}", pending.display()))?;
    }
    result
}

fn compare_directory(
    root: &Path,
    reference: &Path,
    relative: &Path,
    matched: &mut Vec<PathBuf>,
    kept: &mut Vec<PathBuf>,
    folders: &mut Vec<PathBuf>,
) -> Result<()> {
    for entry in fs::read_dir(root.join(relative))? {
        let entry = entry?;
        let path = relative.join(entry.file_name());
        let metadata = entry.metadata()?;
        ensure!(
            metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "目录中有重解析点 {}",
            path.display()
        );
        if metadata.is_dir() {
            compare_directory(root, reference, &path, matched, kept, folders)?;
            if reference.join(&path).is_dir() {
                folders.push(path);
            }
        } else if reference.join(&path).is_file()
            && same_file(&entry.path(), &reference.join(&path))?
        {
            matched.push(path);
        } else {
            kept.push(path);
        }
    }
    Ok(())
}

fn generated_data(path: &Path) -> bool {
    if matches!(
        path.to_str(),
        Some(
            r"MiService\login_report.ini" | r"MiService\SSO_SDK.ini" | r"MiSmartShare\storage.lyra"
        )
    ) {
        return true;
    }
    if path.parent() != Some(Path::new(r"MiService\Icon"))
        || path.extension().is_none_or(|ext| ext != "jpg")
    {
        return false;
    }
    path.file_stem()
        .and_then(|stem| stem.to_str())
        .is_some_and(|stem| {
            stem.len() == 36
                && stem.bytes().enumerate().all(|(index, byte)| {
                    if matches!(index, 8 | 13 | 18 | 23) {
                        byte == b'-'
                    } else {
                        byte.is_ascii_hexdigit()
                    }
                })
        })
}

fn same_file(current: &Path, original: &Path) -> Result<bool> {
    let mut installed = File::options().read(true).share_mode(1).open(current)?;
    let mut source = File::open(original)?;
    if installed.metadata()?.len() != source.metadata()?.len() {
        return Ok(false);
    }
    let mut left = [0u8; 65536];
    let mut right = [0u8; 65536];
    loop {
        let count = installed.read(&mut left)?;
        if count == 0 {
            return Ok(true);
        }
        source.read_exact(&mut right[..count])?;
        if left[..count] != right[..count] {
            return Ok(false);
        }
    }
}

pub(crate) fn move_on_restart(path: &Path, destination: Option<&Path>) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{MOVEFILE_DELAY_UNTIL_REBOOT, MoveFileExW};
    let wide = |file: &Path| {
        file.as_os_str()
            .encode_wide()
            .chain([0])
            .collect::<Vec<_>>()
    };
    let name = wide(path);
    let target = destination.map(wide);
    let next = target
        .as_ref()
        .map_or(std::ptr::null(), |dest| dest.as_ptr());
    if unsafe { MoveFileExW(name.as_ptr(), next, MOVEFILE_DELAY_UNTIL_REBOOT) } == 0 {
        return Err(std::io::Error::last_os_error()).with_context(|| path.display().to_string());
    }
    Ok(())
}

pub fn uninstall(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    action: &str,
) -> Result<bool> {
    let apply = action != "uninstall-preview";
    let full = action == "uninstall-full";
    crate::progress::next("验证托管运行时路径、版本和签名");
    let mut pending = false;
    let root = crate::runtime::managed(profile)?;
    ensure!(
        fs::canonicalize(&root)?
            == fs::canonicalize(crate::runtime::program_files()?)?
                .join(r"HyperFluent\Runtime")
                .join(profile.version),
        "运行时目录已重定向"
    );
    crate::runtime::verify(profile, &root)?;
    if apply && !full {
        crate::services::require_detached(&root)?;
    }
    if full {
        crate::progress::next("核对账号服务归属并检查局域网配置还原");
        let account = crate::services::owns_account(&root)?
            && crate::runtime::clients(profile, "status")? == "registered";
        pending = crate::services::remove_owned(profile, &root)?;
        crate::progress::next("移除托管直连规则");
        crate::direct::run(profile, "remove")?;
        crate::progress::next("清理本次部署生成的小米服务日志");
        pending |= crate::logs::remove(root.metadata()?.created()?, account)?;
    }
    if apply {
        for group in ["camera-drivers", "cast-drivers", "pad-drivers"] {
            crate::progress::next(&format!(
                "核对并卸载驱动 · {}",
                crate::progress::driver(group)
            ));
            let mut state = crate::drivers::run(profile, group, "status", None)?;
            if full && matches!(state.as_str(), "installed" | "partial") {
                state = crate::drivers::run(profile, group, "remove", None)
                    .with_context(|| format!("移除驱动失败：{group}"))?;
            }
            pending |= full && state == "pending";
            ensure!(
                matches!(state.as_str(), "missing" | "external" | "pending"),
                "请先检查并移除托管互联驱动：{group}"
            );
        }
        crate::progress::next("确认直连规则已移除");
        ensure!(
            crate::direct::run(profile, "status")? == "missing",
            "请先移除直连规则"
        );
    }
    let parent = if apply {
        root.parent().unwrap().to_owned()
    } else {
        std::env::temp_dir()
    };
    let staging = parent.join(format!(".hyperfluent-check-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let reference = staging.join("original");
    crate::progress::next("从原始安装包提取文件用于比对");
    let mut matched = Vec::new();
    let mut kept = Vec::new();
    let mut folders = Vec::new();
    let result = deploy(profile, input, installer, &reference).and_then(|()| {
        if root.join("MiService").is_dir() {
            deploy_account(profile, input, installer, &reference)?;
        }
        crate::progress::next("逐项比对运行时文件，保留用户修改");
        compare_directory(
            &root,
            &reference,
            Path::new(""),
            &mut matched,
            &mut kept,
            &mut folders,
        )
    });
    if full && result.is_ok() {
        kept.retain(|path| {
            if generated_data(path) && !reference.join(path).exists() {
                matched.push(path.clone());
                false
            } else {
                true
            }
        });
        let icons = PathBuf::from(r"MiService\Icon");
        if root.join(&icons).is_dir() && !folders.contains(&icons) {
            folders.insert(0, icons);
        }
    }
    fs::remove_dir_all(&staging)?;
    result?;
    let retained = parent.join(format!("{}-保留-{}", profile.version, std::process::id()));
    if apply {
        ensure!(!retained.try_exists()?, "保留目录已存在");
        crate::progress::next("注销小米账号客户端登记");
        crate::runtime::clients(profile, "remove")?;
        let working = match fs::rename(&root, &retained) {
            Ok(()) => &retained,
            Err(error) if full && error.raw_os_error() == Some(32) => {
                move_on_restart(&root, Some(&retained))?;
                pending = true;
                &root
            }
            Err(error) => return Err(error).context("无法卸载，请先退出运行时"),
        };
        let mut deferred = std::collections::HashSet::new();
        crate::progress::next(&format!(
            "清理 {} 个已核对的文件，安排重启后删除占用项",
            matched.len()
        ));
        for path in &matched {
            let file = working.join(path);
            if let Err(error) = fs::remove_file(&file) {
                if !full || !matches!(error.raw_os_error(), Some(5 | 32)) {
                    return Err(error).with_context(|| {
                        format!("未完成清理，剩余文件位于 {}", working.display())
                    });
                }
                move_on_restart(&retained.join(path), None)?;
                deferred.insert(file);
                pending = true;
            }
        }
        for path in folders.iter().map(Some).chain([None]) {
            let folder = path.map_or_else(|| working.clone(), |part| working.join(part));
            if fs::read_dir(&folder)?.next().is_none() && folder != root {
                fs::remove_dir(folder)?;
            } else if full
                && fs::read_dir(&folder)?
                    .all(|entry| entry.is_ok_and(|item| deferred.contains(&item.path())))
            {
                let target = path.map_or_else(|| retained.clone(), |part| retained.join(part));
                move_on_restart(&target, None)?;
                deferred.insert(folder);
            }
        }
    }
    println!(
        "{}",
        serde_json::json!({"applied": apply, "matched":matched.len(), "preserved":kept,"retained":apply.then_some(retained)})
    );
    Ok(pending)
}

pub fn extract(
    input: &mut File,
    installer: &Installer,
    components: &[Component],
    ids: &[String],
    output: &Path,
) -> Result<()> {
    ensure!(!components.is_empty(), "此运行时版本仅支持清单查看");
    ensure!(!ids.is_empty(), "请指定组件");
    let mut selected = Vec::new();
    for id in ids {
        let component = components
            .iter()
            .find(|item| item.id == id)
            .with_context(|| format!("未知组件 {id}"))?;
        selected.push(component);
    }
    fs::create_dir(output).with_context(|| format!("需要全新的输出目录 {}", output.display()))?;
    for (name, archive) in &installer.archives {
        let group: Vec<_> = selected
            .iter()
            .filter(|item| item.archive == name)
            .collect();
        if group.is_empty() {
            continue;
        }
        let destination = output.join(group[0].directory);
        let label = format!("{name}.7z");
        let members: Vec<_> = group
            .iter()
            .map(|item| item.member.replace('\\', "/"))
            .collect();
        unpack(input, archive, &label, &destination, &members)?;
        for item in group {
            let path = output.join(&item.path);
            crate::trust::open_verified(&path)
                .with_context(|| format!("提取文件验证失败 {}", path.display()))?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn normalize_member_handles_separators_and_dot_prefix() {
        assert_eq!(
            normalize_member(r"MiSmartShare\MiDropShellExt.dll"),
            "MiSmartShare/MiDropShellExt.dll"
        );
        assert_eq!(
            normalize_member("./XiaomiPCManager.exe"),
            "XiaomiPCManager.exe"
        );
    }

    #[test]
    fn entry_target_rejects_unsafe_paths_and_reparse_points() {
        let root = Path::new(r"C:\Temp\dest");
        for bad in [
            "../escape.dll",
            r"a\..\..\escape.dll",
            "/absolute.dll",
            r"\absolute.dll",
            r"C:\Windows\evil.dll",
            "bad\0name.dll",
            "",
        ] {
            let entry = ArchiveEntry::new_file(bad);
            assert!(
                entry_target(root, &entry).is_err(),
                "expected rejection for {bad:?}"
            );
        }

        let mut reparse = ArchiveEntry::new_file("ok.dll");
        reparse.has_windows_attributes = true;
        reparse.windows_attributes = FILE_ATTRIBUTE_REPARSE_POINT;
        assert!(entry_target(root, &reparse).is_err());

        let good = ArchiveEntry::new_file("MiSmartShare/MiDropShellExt.dll");
        assert_eq!(
            entry_target(root, &good).unwrap(),
            root.join("MiSmartShare").join("MiDropShellExt.dll")
        );
    }

    #[test]
    fn section_reader_clamps_bounds_and_seeks() {
        let path = std::env::temp_dir().join(format!(
            "hyperfluent-section-test-{}.bin",
            std::process::id()
        ));
        {
            let mut file = File::create(&path).unwrap();
            file.write_all(b"HEADER0123456789TRAILER").unwrap();
        }
        let mut file = File::open(&path).unwrap();
        {
            let mut section = SectionReader::new(&mut file, 6, 10).unwrap();
            let mut buf = Vec::new();
            section.read_to_end(&mut buf).unwrap();
            assert_eq!(buf, b"0123456789");

            assert_eq!(section.seek(SeekFrom::End(-4)).unwrap(), 6);
            let mut tail = [0u8; 4];
            section.read_exact(&mut tail).unwrap();
            assert_eq!(&tail, b"6789");

            assert!(section.seek(SeekFrom::Start(0)).is_ok());
            assert!(section.seek(SeekFrom::Current(-1)).is_err());
        }
        assert!(SectionReader::new(&mut file, 6, 100).is_err());
        let _ = fs::remove_file(path);
    }

    #[test]
    #[ignore]
    fn deploy_and_drivers_from_env_installer() {
        let installer_path = PathBuf::from(
            std::env::var("HF_TEST_INSTALLER").expect("set HF_TEST_INSTALLER to run this test"),
        );
        let (mut file, _) = crate::trust::open_verified(&installer_path).unwrap();
        let package = crate::installer::parse(&mut file).unwrap();
        let profile = crate::adapter::profile(&package.manifest.product_version).unwrap();

        let base = std::env::temp_dir().join(format!("hyperfluent-unpack-smoke-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let runtime_dir = base.join(profile.version);
        deploy(profile, &mut file, &package, &runtime_dir).unwrap();
        deploy_account(profile, &mut file, &package, &runtime_dir).unwrap();

        let driver_members: Vec<String> = [
            "MiSmartShare/devcon.exe",
            "MiSmartShare/Drivers/Bus/XiaomiBusEnumerator.inf",
            "MiSmartShare/Drivers/HID/VirtualHID.inf",
            "MiSmartShare/Drivers/Display/VirtualDisplayDriver.inf",
            "MiSmartShare/Drivers/Audio/VirtualAudio.inf",
            "MiSmartShare/Drivers/Camera/virtualcamera.inf",
        ]
        .into_iter()
        .map(str::to_owned)
        .collect();
        let drivers_dir = base.join("drivers");
        unpack(
            &mut file,
            &package.archives["main"],
            "main.7z",
            &drivers_dir,
            &driver_members,
        )
        .unwrap();
        for member in &driver_members {
            assert!(drivers_dir.join(member).is_file(), "missing {member}");
        }
        fs::remove_dir_all(&base).unwrap();
    }
}
