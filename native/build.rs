fn main() {
    // Without this, the dylib records its absolute build path as its install name.
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("macos") {
        println!("cargo:rustc-cdylib-link-arg=-Wl,-install_name,@rpath/libunity_wry.dylib");
    }
}
