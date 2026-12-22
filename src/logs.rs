use anyhow::{Context, Result};
use std::fs::{self, File};
use std::io::ErrorKind;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::Path;
use std::time::SystemTime;
use windows_sys::Win32::Foundation::ERROR_SHARING_VIOLATION;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_SHARE_READ, FILE_SHARE_WRITE,
};
use windows_sys::Win32::UI::Shell::CSIDL_COMMON_APPDATA;

fn log_name(folder: &str, name: &str, account: bool) -> bool {
    let prefix = match folder {
        r"PCManager\logs\service"
        | r"PCManager\logs\business"
        | r"PCManager\logs\mi_smart_share_host" => "log_",
        r"PCManager\logs\svrc_adapter" => "svrc_adapter_log_",
        r"PCManager\logs\app_side_action" => "app_side_action_log_",
        "MiService" => return account && matches!(name, "miservice.log" | "sso_log.txt"),
        r"MiDeviceService\log" => return account && name == "MiDeviceService_log.txt",
        r"privacy\log" => {
            return name == "XiaomiHost_log.txt" || account && name == "MiService_log.txt";
        }
        r"AIot\Log" => {
            return matches!(
                name,
                "smart_share_log.txt" | "smart_share_device_log.txt" | "MiSmartShareHandoff.txt"
            ) || account && name == "misso_log.txt";
        }
        _ => return false,
    };
    name.strip_prefix(prefix).is_some_and(|date| {
        date.len() == 10
            && date.bytes().enumerate().all(|(index, byte)| {
                if matches!(index, 4 | 7) {
                    byte == b'-'
                } else {
                    byte.is_ascii_digit()
                }
            })
    })
}

fn clean_folder(base: &Path, folder: &str, installed: SystemTime, account: bool) -> Result<bool> {
    let mut path = base.to_owned();
    let mut held = Vec::new();
    for part in Path::new("MI").join(folder).iter() {
        path.push(part);
        let directory = match File::options()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&path)
        {
            Ok(directory) => directory,
            Err(error) if error.kind() == ErrorKind::NotFound => return Ok(false),
            Err(error) => return Err(error.into()),
        };
        if directory.metadata()?.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Ok(false);
        }
        held.push(directory);
    }
    let mut pending = false;
    for entry in fs::read_dir(path)? {
        let entry = entry?;
        if !entry
            .file_name()
            .to_str()
            .is_some_and(|name| log_name(folder, name, account))
        {
            continue;
        }
        let metadata = entry.metadata()?;
        if metadata.is_file()
            && metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
            && metadata.created()? >= installed
        {
            let file = entry.path();
            if let Err(error) = fs::remove_file(&file) {
                if error.raw_os_error() != Some(ERROR_SHARING_VIOLATION as i32) {
                    return Err(error).with_context(|| format!("无法清理日志 {}", file.display()));
                }
                crate::stage::move_on_restart(&file, None)?;
                pending = true;
            }
        }
    }
    Ok(pending)
}

pub fn remove(installed: SystemTime, account: bool) -> Result<bool> {
    let mut pending = false;
    let base = crate::runtime::shell_folder(CSIDL_COMMON_APPDATA)?;
    for folder in [
        r"PCManager\logs\service",
        r"PCManager\logs\business",
        r"PCManager\logs\mi_smart_share_host",
        r"PCManager\logs\svrc_adapter",
        r"PCManager\logs\app_side_action",
        r"privacy\log",
        r"AIot\Log",
        "MiService",
        r"MiDeviceService\log",
    ] {
        pending |= clean_folder(&base, folder, installed, account)?;
    }
    Ok(pending)
}
