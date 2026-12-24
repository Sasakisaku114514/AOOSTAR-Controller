fn main() {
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
