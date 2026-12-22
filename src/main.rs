mod adapter;
mod direct;
mod drivers;
mod installer;
mod logs;
mod progress;
mod runtime;
mod services;
mod stage;
mod trust;

use anyhow::{Context, Result, bail, ensure};
use serde_json::json;
use std::{env, path::Path};

fn main() -> Result<()> {
    let argv: Vec<_> = env::args().skip(1).collect();
    let mut args = argv.as_slice();
    if let [flag, id, rest @ ..] = args
        && flag == "--progress"
    {
        progress::connect(id)?;
        args = rest;
    }
    let (profile, args) = match args {
        [option, version, rest @ ..] if option == "--runtime" => (
            adapter::profile(version).context("未适配的运行时版本")?,
            rest,
        ),
        rest => (adapter::PROFILES[0], rest),
    };
    if let [command, action, pid] = args
        && command == "lan"
        && action == "recover"
    {
        return services::lan::recover(profile, pid.parse().context("需要自检时的互联服务进程号")?);
    }
    if let [command, action] = args
        && command == "lan"
    {
        return services::lan::run(profile, action);
    }
    if let [command, action, rest @ ..] = args
        && matches!(
            command.as_str(),
            "pad-drivers" | "cast-drivers" | "camera-drivers"
        )
    {
        let state = match (action.as_str(), rest) {
            ("status" | "remove", []) => drivers::run(profile, command, action, None)?,
            ("install", [path]) => drivers::install(profile, command, Path::new(path))?,
            _ => bail!("{command} status | install <原始安装包> | remove"),
        };
        println!("{}", json!({"state":state}));
        return Ok(());
    }
    if let [command, action] = args
        && command == "clients"
    {
        let state = runtime::clients(profile, action)?;
        println!("{}", json!({"state":state}));
        return Ok(());
    }
    if let [command, action] = args
        && command == "direct"
    {
        let state = direct::run(profile, action)?;
        println!("{}", json!({"state":state}));
        return Ok(());
    }
    if let [command, action, targets @ ..] = args
        && command == "services"
    {
        progress::begin(targets.len());
        return services::run(profile, action, targets);
    }
    if let [command, root] = args
        && command == "verify"
    {
        runtime::verify(profile, Path::new(root))?;
        println!(
            "{}",
            json!({"runtime":profile.version, "adapter":profile.id})
        );
        return Ok(());
    }
    let with_account =
        matches!(args, [command, _, option, ..] if command == "setup" && option == "--account");
    let with_device = with_account && services::is_xiaomi_pc() && services::device_service_missing();
    let groups = match args {
        [command, _, groups @ ..] if command == "setup" || command == "setup-drivers" => {
            let groups = if with_account { &groups[1..] } else { groups };
            ensure!(command == "setup" || !groups.is_empty(), "请选择驱动组");
            drivers::check_plan(profile, groups)?;
            groups
        }
        _ => &[][..],
    };
    let (path, request) = match args {
        [command, path, ..] if command == "setup" || command == "setup-drivers" => (path, None),
        [command, path]
            if matches!(
                command.as_str(),
                "inspect"
                    | "deploy"
                    | "deploy-account"
                    | "uninstall"
                    | "uninstall-preview"
                    | "uninstall-full"
            ) =>
        {
            (path, None)
        }
        [command, path, output, ids @ ..] if command == "stage" => (path, Some((output, ids))),
        _ => bail!(
            "hyperfluent-core [--runtime <版本>] inspect <exe> | stage <exe> <新目录> <组件...> | deploy <exe> | setup <exe> [--account] [驱动组...] | setup-drivers <exe> <驱动组...> | deploy-account <exe> | verify <版本目录> | uninstall-preview <exe> | uninstall <exe> | services <操作> [名称...] | lan status/apply/restore | lan recover <pid> | direct status/enable/remove | (pad-drivers|cast-drivers|camera-drivers) status/install <exe>/remove | clients status/register/remove"
        ),
    };
    progress::begin(match args[0].as_str() {
        "setup" => {
            5 + 2 * usize::from(with_account)
                + usize::from(with_device)
                + services::INTERCONNECT.len()
                + groups.len()
        }
        "setup-drivers" => 3 + groups.len(),
        "deploy" => 5,
        "uninstall-full" => 15 + services::SERVICES.len(),
        "deploy-account" => 4,
        _ => 3,
    });
    progress::next("验证安装包数字签名和小米发布者");
    let (mut file, publisher) = trust::open_verified(Path::new(path))?;
    progress::next("读取安装包版本和归档目录");
    let installer = installer::parse(&mut file).context("无法读取小米电脑管家安装包")?;
    progress::next("核对互联、账号和右键扩展组件清单");
    let components = adapter::components(&installer)?;
    if !matches!(args[0].as_str(), "inspect" | "stage") {
        ensure!(
            installer.manifest.product_version == profile.version,
            "安装包与所选版本 {} 不一致",
            profile.version
        );
    }
    if matches!(
        args[0].as_str(),
        "uninstall" | "uninstall-preview" | "uninstall-full"
    ) {
        let pending = stage::uninstall(profile, &mut file, &installer, &args[0])?;
        if pending {
            std::process::exit(3010);
        }
        return Ok(());
    }
    if matches!(args[0].as_str(), "deploy" | "setup") {
        progress::next("检查已有安装及同名服务冲突");
        services::check_new_install()?;
        if with_account {
            services::check_new_account()?;
        }
        progress::next("解压小米电脑管家主程序和互联组件");
        stage::deploy(profile, &mut file, &installer, &runtime::managed(profile)?)?;
        if with_account {
            progress::next("提取并验证小米账号组件");
            stage::deploy_account(profile, &mut file, &installer, &runtime::managed(profile)?)?;
            services::run(profile, "start", &["MiService".to_owned()])?;
            if with_device {
                services::run(profile, "start", &["MiDeviceService".to_owned()])?;
            }
        }
    }
    if matches!(args[0].as_str(), "setup" | "setup-drivers") {
        if args[0] == "setup" {
            services::start_interconnect(profile)?;
        }
        for group in groups {
            progress::next(&format!("安装驱动 · {}", progress::driver(group)));
            drivers::install_from(profile, group, &mut file, &installer)
                .with_context(|| format!("未能安装 {group}"))?;
        }
        return Ok(());
    }
    if args[0] == "deploy-account" {
        progress::next("提取并验证小米账号组件");
        stage::deploy_account(profile, &mut file, &installer, &runtime::managed(profile)?)?;
    }
    if let Some((output, ids)) = request {
        stage::extract(&mut file, &installer, &components, ids, Path::new(output))?;
    }
    let packages: Vec<_> = installer
        .manifest
        .packages
        .iter()
        .map(|package| {
            json!({
                "name": package.name,
                "files": package.files.len(),
                "bytes": installer.archives[&package.name].size,
            })
        })
        .collect();
    let report = json!({
        "core": env!("CARGO_PKG_VERSION"),
        "publisher": publisher,
        "runtime": installer.manifest.product_version,
        "adapter": adapter::profile(&installer.manifest.product_version).map(|item| item.id),
        "models": installer.manifest.models,
        "packages": packages,
        "components": components,
    });
    println!("{report}");
    Ok(())
}
