fn main(){
    // The x64 GNU CRT bundled with this Rust toolchain uses the undecorated
    // DLL entry point. rust-lld otherwise looks for _DllMainCRTStartup.
    if std::env::var("TARGET").as_deref()==Ok("x86_64-pc-windows-gnu"){
        println!("cargo:rustc-cdylib-link-arg=--entry=DllMainCRTStartup");
    }
}
