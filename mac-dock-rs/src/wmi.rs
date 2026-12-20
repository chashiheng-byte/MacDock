//! Display brightness through WMI's COM API (as the C# build does with System.Management): no PowerShell or other
//! child processes. Call off the UI thread; each call initialises COM for its own thread.
use windows::core::{w, BSTR};
use windows::Win32::System::Com::*;
use windows::Win32::System::Variant::{
    VariantClear, VARIANT, VT_BSTR, VT_I2, VT_I4, VT_I8, VT_INT, VT_R4, VT_R8, VT_UI1, VT_UI2, VT_UI4, VT_UI8, VT_UINT,
};
use windows::Win32::System::Wmi::*;

/// RAII wrapper ensuring `VariantClear` is always paired with populated `VARIANT` values.
struct OwnedVariant(VARIANT);

impl Default for OwnedVariant {
    fn default() -> Self {
        Self(VARIANT::default())
    }
}

impl Drop for OwnedVariant {
    fn drop(&mut self) {
        unsafe {
            let _ = VariantClear(&mut self.0);
        }
    }
}

/// Safely extract an `i32` from a `VARIANT` by validating its `vt` tag before reading union fields.
fn variant_to_i32(v: &VARIANT) -> Option<i32> {
    unsafe {
        let vt = v.Anonymous.Anonymous.vt;
        let u = &v.Anonymous.Anonymous.Anonymous;
        match vt {
            VT_UI1 => Some(u.bVal as i32),
            VT_I2 => Some(u.iVal as i32),
            VT_UI2 => Some(u.uiVal as i32),
            VT_I4 => Some(u.lVal),
            VT_UI4 => i32::try_from(u.ulVal).ok(),
            VT_INT => Some(u.intVal),
            VT_UINT => i32::try_from(u.uintVal).ok(),
            VT_I8 => i32::try_from(u.llVal).ok(),
            VT_UI8 => i32::try_from(u.ullVal).ok(),
            VT_R4 => {
                let f = u.fltVal;
                (f.is_finite() && f >= -2147483648.0 && f < 2147483648.0).then_some(f.round() as i32)
            }
            VT_R8 => {
                let f = u.dblVal;
                (f.is_finite() && f >= i32::MIN as f64 && f <= i32::MAX as f64).then_some(f.round() as i32)
            }
            VT_BSTR => BSTR::try_from(v).ok().and_then(|s| s.to_string().trim().parse::<i32>().ok()),
            _ => None,
        }
    }
}

fn variant_to_bstr(v: &VARIANT) -> Option<BSTR> {
    unsafe {
        if v.Anonymous.Anonymous.vt != VT_BSTR {
            return None;
        }
    }
    BSTR::try_from(v).ok()
}

fn services() -> Option<IWbemServices> {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
        let loc: IWbemLocator = CoCreateInstance(&WbemLocator, None, CLSCTX_INPROC_SERVER).ok()?;
        let svc = loc.ConnectServer(&BSTR::from("ROOT\\WMI"), &BSTR::new(), &BSTR::new(), &BSTR::new(), 0, &BSTR::new(), None).ok()?;
        let _ = CoSetProxyBlanket(&svc, 10 /* RPC_C_AUTHN_WINNT */, 0 /* RPC_C_AUTHZ_NONE */, None, RPC_C_AUTHN_LEVEL_CALL, RPC_C_IMP_LEVEL_IMPERSONATE, None, EOAC_NONE);
        Some(svc)
    }
}

fn first(svc: &IWbemServices, query: &str) -> Option<IWbemClassObject> {
    unsafe {
        let e = svc.ExecQuery(&BSTR::from("WQL"), &BSTR::from(query), WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY, None).ok()?;
        let mut row = [None];
        let mut n = 0u32;
        let _ = e.Next(WBEM_INFINITE, &mut row, &mut n);
        if n == 0 {
            return None;
        }
        row[0].take()
    }
}

/// Internal panel brightness 0..100, or None when Windows exposes no adjustable display (most desktop monitors).
pub fn brightness() -> Option<i32> {
    let svc = services()?;
    let o = first(&svc, "SELECT CurrentBrightness FROM WmiMonitorBrightness")?;
    unsafe {
        let mut v = OwnedVariant::default();
        o.Get(w!("CurrentBrightness"), 0, &mut v.0, None, None).ok()?;
        variant_to_i32(&v.0)
    }
}

/// WmiMonitorBrightnessMethods.WmiSetBrightness(Timeout = 1, Brightness = percent).
pub fn set_brightness(percent: i32) -> bool {
    let Some(svc) = services() else { return false };
    let Some(inst) = first(&svc, "SELECT * FROM WmiMonitorBrightnessMethods") else { return false };
    unsafe {
        let mut path = OwnedVariant::default();
        if inst.Get(w!("__PATH"), 0, &mut path.0, None, None).is_err() {
            return false;
        }
        let Some(path) = variant_to_bstr(&path.0) else { return false };
        let mut class = None;
        if svc.GetObject(&BSTR::from("WmiMonitorBrightnessMethods"), WBEM_GENERIC_FLAG_TYPE(0), None, Some(&mut class), None).is_err() {
            return false;
        }
        let Some(class) = class else { return false };
        let mut sig = None;
        if class.GetMethod(w!("WmiSetBrightness"), 0, &mut sig, std::ptr::null_mut()).is_err() {
            return false;
        }
        let Some(sig) = sig else { return false };
        let Ok(args) = sig.SpawnInstance(0) else { return false };
        // CIM uint32 travels as VT_I4, uint8 as VT_UI1.
        let timeout = OwnedVariant(VARIANT::from(1i32));
        let level = OwnedVariant(VARIANT::from(percent.clamp(0, 100) as u8));
        let _ = args.Put(w!("Timeout"), 0, &timeout.0, 0);
        let _ = args.Put(w!("Brightness"), 0, &level.0, 0);
        svc.ExecMethod(&path, &BSTR::from("WmiSetBrightness"), WBEM_GENERIC_FLAG_TYPE(0), None, &args, None, None).is_ok()
    }
}
