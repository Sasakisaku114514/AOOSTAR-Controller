fn main() {
    println!("cargo:rerun-if-changed=../../Directory.Build.props");
    let version = include_str!("../../Directory.Build.props")
        .split_once("<FileVersion>")
        .and_then(|(_, tail)| tail.split_once("</FileVersion>"))
        .map(|(value, _)| value.trim())
        .expect("missing FileVersion");
    let (release, revision) = version.rsplit_once('.').expect("missing build revision");
    let package = env!("CARGO_PKG_VERSION");
    assert_eq!(release, package.split('-').next().unwrap());
    revision.parse::<u16>().expect("invalid build revision");
    let suffix = &package[release.len()..];
    println!("cargo:rustc-env=AOOSTAR_BUILD_VERSION={version}{suffix}");

    #[cfg(windows)]
    {
        println!("cargo:rerun-if-changed=app.rc");
        println!("cargo:rerun-if-changed=../AOOSTAR.UI/Assets/appicon.ico");
        winresource::WindowsResource::new()
            .set_resource_file("app.rc")
            .compile()
            .expect("embed Windows application icon");
    }
}
