use crate::{adapter::Profile, installer, runtime, stage, trust};
use anyhow::{Context, Result, ensure};
use std::{fs, path::Path, process::Command};

pub fn check_plan(profile: Profile, groups: &[String]) -> Result<()> {
    for (index, group) in groups.iter().enumerate() {
        ensure!(
            matches!(
                group.as_str(),
                "pad-drivers" | "cast-drivers" | "camera-drivers"
            ),
            "未知驱动组：{group}"
        );
        ensure!(!groups[..index].contains(group), "重复的驱动组：{group}");
        ensure!(group != "pad-drivers" || index == 0, "请先安装虚拟总线");
    }
    if let Some(first) = groups.first()
        && first != "pad-drivers"
    {
        ensure!(
            run(profile, "pad-drivers", "status", None)? == "installed",
            "请先核对小米虚拟总线"
        );
    }
    for group in groups {
        let state = run(profile, group, "status", None)?;
        ensure!(state == "missing", "{group} 状态为 {state}，未开始安装");
    }
    Ok(())
}

pub fn install(profile: Profile, group: &str, path: &Path) -> Result<String> {
    let (mut file, _) = trust::open_verified(path)?;
    let package = installer::parse(&mut file)?;
    install_from(profile, group, &mut file, &package)
}

pub fn install_from(
    profile: Profile,
    group: &str,
    file: &mut fs::File,
    package: &installer::Installer,
) -> Result<String> {
    let root = runtime::managed(profile)?;
    runtime::verify(profile, &root)?;
    ensure!(
        package.manifest.product_version == profile.version,
        "请使用与托管运行时匹配的原始安装包"
    );
    let archive = package.archives.get("main").context("原包缺少 main 归档")?;
    let staging = root.join(format!(".pad-drivers-{}", std::process::id()));
    fs::create_dir(&staging).context("需要管理员权限或临时目录已存在")?;
    let result = (|| {
        let members: &[&str] = match group {
            "camera-drivers" => &[
                "Drivers/Camera/virtualcamera.inf",
                "Drivers/Camera/virtualcamera.cat",
                "Drivers/Camera/VirtualCamera.sys",
                "Drivers/Camera/VirtualCameraMft0.dll",
            ],
            "cast-drivers" => &[
                "Drivers/Display/VirtualDisplayDriver.inf",
                "Drivers/Display/virtualdisplaydriver.cat",
                "Drivers/Display/VirtualDisplayDriver.dll",
                "Drivers/Audio/VirtualAudio.inf",
                "Drivers/Audio/virtualaudio.cat",
                "Drivers/Audio/VirtualAudio.sys",
            ],
            "pad-drivers" => &[
                "devcon.exe",
                "Drivers/Bus/XiaomiBusEnumerator.inf",
                "Drivers/Bus/xiaomibusenumerator.cat",
                "Drivers/Bus/XiaomiBusEnumerator.sys",
                "Drivers/HID/VirtualHID.inf",
                "Drivers/HID/virtualhid.cat",
                "Drivers/HID/VirtualHID.sys",
            ],
            _ => anyhow::bail!("未知驱动组"),
        };
        let members: Vec<_> = members
            .iter()
            .map(|name| format!("MiSmartShare/{name}"))
            .collect();
        stage::unpack(file, archive, "main.7z", &staging, &members)?;
        let _verified: Vec<_> = members
            .iter()
            .filter(|name| {
                name.ends_with(".exe") || name.ends_with(".sys") || name.ends_with(".dll")
            })
            .map(|name| trust::open_verified(&staging.join(name)))
            .collect::<Result<_>>()?;
        run(
            profile,
            group,
            "install",
            Some(&staging.join("MiSmartShare")),
        )
    })();
    fs::remove_dir_all(staging)?;
    result
}

pub fn run(profile: Profile, group: &str, action: &str, source: Option<&Path>) -> Result<String> {
    let system = stage::system_directory()?;
    let mut command = Command::new(system.join(r"WindowsPowerShell\v1.0\powershell.exe"));
    if let Some(path) = source {
        command.env("HF_PAD_SOURCE", path);
    }
    let output = command
        .current_dir(&system)
        .env(
            "PSModulePath",
            system.join(r"WindowsPowerShell\v1.0\Modules"),
        )
        .env("HF_RUNTIME_VERSION", profile.version)
        .env("HF_PAD_GROUP", group)
        .env("HF_PAD_ACTION", action)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            include_str!("drivers.ps1"),
        ])
        .output()
        .context("无法检查互联驱动")?;
    ensure!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    Ok(String::from_utf8(output.stdout)?.trim().to_owned())
}
