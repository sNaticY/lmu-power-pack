//! Build-pinned fixed UI-context bridge. Explicitly loaded; never unload while LMU runs.
//! No code-page patch, arbitrary script/address RPC, race loading or driving command.
#![no_std]
use core::{ffi::c_void, panic::PanicInfo, ptr,
    sync::atomic::{AtomicU32, AtomicU64, AtomicUsize, Ordering}};

#[link(name="kernel32",kind="raw-dylib")]
unsafe extern "system" {
    fn GetModuleHandleW(name:*const u16)->*mut c_void;
    fn GetCurrentProcessId()->u32;
    fn GetCurrentThreadId()->u32;
    fn GetTickCount64()->u64;
}
#[panic_handler]
fn panic(_: &PanicInfo)->! { loop { core::hint::spin_loop(); } }
#[unsafe(no_mangle)]
pub unsafe extern "C" fn memset(dest:*mut u8,value:i32,count:usize)->*mut u8 {
    for i in 0..count { unsafe { ptr::write_volatile(dest.add(i),value as u8); } } dest
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn memcpy(dest:*mut u8,src:*const u8,count:usize)->*mut u8 {
    for i in 0..count { unsafe { ptr::write_volatile(dest.add(i),ptr::read_volatile(src.add(i))); } } dest
}
#[unsafe(no_mangle)]
pub static _fltused:i32=0;
#[unsafe(no_mangle)]
pub extern "system" fn DllMain(_: *mut c_void,_:u32,_:*mut c_void)->i32 { 1 }

#[repr(C)]
#[derive(Clone,Copy)]
pub struct Config { magic:u64, pid:u32, port:u16, command:u16, nonce:[u8;32], owner:[u8;32], details:[u8;1024] }
const MAGIC:u64=0x4c4d554342303032;
const WORDS:usize=128;
const CAPACITY:usize=8192;
// 0 idle, 1 preparing, 2 queued, 3 executing, 4 script returned (NOT a JS receipt),
// 5 readiness timeout, 6 wrong thread, 7 unsafe/stale View (quarantined),
// 8 cancellation acknowledged, 9 cancellation pending, 18 competing vptr.
#[unsafe(no_mangle)]
pub static LMU_CONTEXT_STATE:AtomicU32=AtomicU32::new(0);
#[unsafe(no_mangle)]
pub static LMU_CONTEXT_THREAD:AtomicU32=AtomicU32::new(0);
#[unsafe(no_mangle)]
pub static LMU_CONTEXT_ACTIVE:AtomicU32=AtomicU32::new(0);
static MANAGER_SLOT:AtomicUsize=AtomicUsize::new(0);
static MANAGER:AtomicUsize=AtomicUsize::new(0);
static VIEW:AtomicUsize=AtomicUsize::new(0);
static ORIGINAL:AtomicUsize=AtomicUsize::new(0);
static EXPECTED_THREAD:AtomicU32=AtomicU32::new(0);
static DEADLINE:AtomicU64=AtomicU64::new(0);
static mut TABLE:[usize;WORDS+1]=[0;WORDS+1];
static mut SCRIPT:[u8;CAPACITY]=[0;CAPACITY];

unsafe fn table()->usize { unsafe { ptr::addr_of_mut!(TABLE).cast::<usize>().add(1) as usize } }
unsafe fn current(view:usize)->bool {
    let slot=MANAGER_SLOT.load(Ordering::Acquire);
    let manager=MANAGER.load(Ordering::Acquire);
    // Do not dereference an old manager after replacement.
    slot!=0 && manager!=0 && unsafe { ptr::read_volatile(slot as *const usize)==manager
        && ptr::read_volatile((manager+0x1b0) as *const usize)==view }
}
unsafe fn restore(view:usize)->bool {
    if !unsafe { current(view) } { return false; }
    let atom=unsafe { &*(view as *const AtomicUsize) };
    atom.compare_exchange(unsafe { table() },ORIGINAL.load(Ordering::Acquire),Ordering::AcqRel,Ordering::Acquire).is_ok()
}
unsafe extern "system" fn advance_hook(view:*mut c_void,time:f64)->u32 {
    LMU_CONTEXT_ACTIVE.fetch_add(1,Ordering::AcqRel);
    let original=ORIGINAL.load(Ordering::Acquire);
    let advance:unsafe extern "system" fn(*mut c_void,f64)->u32=
        unsafe { core::mem::transmute(ptr::read((original+0x30) as *const usize)) };
    let result=unsafe { advance(view,time) };
    let tid=unsafe { GetCurrentThreadId() };
    LMU_CONTEXT_THREAD.store(tid,Ordering::Release);
    let status=if view as usize!=VIEW.load(Ordering::Acquire) || !unsafe { current(view as usize) } { 7 }
        else if tid!=EXPECTED_THREAD.load(Ordering::Acquire) { 6 }
        else if LMU_CONTEXT_STATE.load(Ordering::Acquire)==9 { 8 }
        else if unsafe { GetTickCount64() }>DEADLINE.load(Ordering::Acquire) { 5 }
        else { 0 };
    if status!=0 {
        let restored=unsafe { restore(view as usize) };
        LMU_CONTEXT_STATE.store(if restored {status} else {7},Ordering::Release);
    } else {
        let ready:unsafe extern "system" fn(*mut c_void)->bool=
            unsafe { core::mem::transmute(ptr::read((original+0x1e0) as *const usize)) };
        if unsafe { ready(view) } {
            // Claim execution before restoring. Cancellation either wins this CAS or reports
            // execution already claimed; it never falsely promises that mutation was cancelled.
            let claimed=LMU_CONTEXT_STATE.compare_exchange(2,3,Ordering::AcqRel,Ordering::Acquire).is_ok();
            if !unsafe { restore(view as usize) } {
                LMU_CONTEXT_STATE.store(7,Ordering::Release);
            } else if !claimed {
                LMU_CONTEXT_STATE.store(8,Ordering::Release);
            } else {
                let execute:unsafe extern "system" fn(*mut c_void,*const u8)=
                    unsafe { core::mem::transmute(ptr::read((original+0x1f0) as *const usize)) };
                unsafe { execute(view,ptr::addr_of!(SCRIPT).cast()); }
                LMU_CONTEXT_STATE.store(4,Ordering::Release);
            }
        }
    }
    LMU_CONTEXT_ACTIVE.fetch_sub(1,Ordering::Release); // No shared script/table access after this point.
    result
}

struct Writer { len:usize }
impl Writer {
    unsafe fn bytes(&mut self,bytes:&[u8])->bool {
        if self.len+bytes.len()>=CAPACITY { return false; }
        for b in bytes {
            unsafe { ptr::write(ptr::addr_of_mut!(SCRIPT).cast::<u8>().add(self.len),*b); }
            self.len+=1;
        }
        true
    }
    unsafe fn number(&mut self,mut n:u16)->bool {
        let mut digits=[0u8;5];let mut i=5;
        loop { i-=1;digits[i]=b'0'+(n%10) as u8;n/=10;if n==0 { break; } }
        unsafe { self.bytes(&digits[i..]) }
    }
}
unsafe fn known_image(base:usize,timestamp:u32,size:u32)->bool {
    if base==0 || unsafe { ptr::read_unaligned(base as *const u16) }!=0x5a4d { return false; }
    let pe=unsafe { ptr::read_unaligned((base+0x3c) as *const u32) } as usize;
    pe<=4096 && unsafe { ptr::read_unaligned((base+pe) as *const u32)==0x4550
        && ptr::read_unaligned((base+pe+8) as *const u32)==timestamp
        && ptr::read_unaligned((base+pe+0x50) as *const u32)==size }
}

#[unsafe(no_mangle)]
pub unsafe extern "system" fn LmuContextRequest(config:*const Config)->u32 {
    if config.is_null() { return 10; }
    let c=unsafe { ptr::read_unaligned(config) };
    if c.magic!=MAGIC || c.pid!=unsafe { GetCurrentProcessId() } || c.port==0
        || !(1..=5).contains(&c.command) || !c.nonce.iter().all(|b|b.is_ascii_hexdigit())
        || !c.owner.iter().all(|b|b.is_ascii_hexdigit()) { return 11; }
    let length=c.details.iter().position(|b|*b==0).unwrap_or(1024);
    if length>=1024 || (c.command==2 && length==0)
        || !c.details[..length].iter().all(|b|b.is_ascii_alphanumeric() || [b'+',b'/',b'='].contains(b))
        || !c.details[length..].iter().all(|b|*b==0) { return 11; }
    let old=LMU_CONTEXT_STATE.load(Ordering::Acquire);
    if ![0,4,5,6,8,18].contains(&old) || LMU_CONTEXT_ACTIVE.load(Ordering::Acquire)!=0
        || LMU_CONTEXT_STATE.compare_exchange(old,1,Ordering::AcqRel,Ordering::Acquire).is_err() { return 12; }
    // Validate afresh on every request: no cached process, manager or View lifetime assumption.
    let game=unsafe { GetModuleHandleW(ptr::null()) } as usize;
    let name=[99u16,111,104,116,109,108,46,87,105,110,100,111,119,115,68,101,115,107,116,111,112,46,100,108,108,0];
    let cohtml=unsafe { GetModuleHandleW(name.as_ptr()) } as usize;
    let error=unsafe { prepare(c,game,cohtml) };
    if error!=0 { LMU_CONTEXT_STATE.store(0,Ordering::Release); }
    error
}
unsafe fn prepare(c:Config,game:usize,cohtml:usize)->u32 {
    if !unsafe { known_image(game,0x6abeae6b,0x3d41000) && known_image(cohtml,0x69f777c0,0x729000) } { return 13; }
    let slot=game+0x3b7b1f8;
    let manager=unsafe { ptr::read_volatile(slot as *const usize) };
    if manager==0 { return 14; }
    let view=unsafe { ptr::read_volatile((manager+0x1b0) as *const usize) };
    if view==0 { return 15; }
    let original=unsafe { ptr::read_volatile(view as *const usize) };
    if original!=cohtml+0x5f56d0
        || unsafe { ptr::read((original+0x30) as *const usize) }!=cohtml+0x72a50
        || unsafe { ptr::read((original+0x1f0) as *const usize) }!=cohtml+0xb4ec8
        || unsafe { ptr::read((original+0x1e0) as *const usize) }!=cohtml+0x549a28 { return 16; }
    MANAGER_SLOT.store(slot,Ordering::Release);MANAGER.store(manager,Ordering::Release);
    VIEW.store(view,Ordering::Release);ORIGINAL.store(original,Ordering::Release);
    EXPECTED_THREAD.store(unsafe { ptr::read_volatile((manager+0x28) as *const u32) },Ordering::Release);
    LMU_CONTEXT_THREAD.store(0,Ordering::Release);
    let mut writer=Writer {len:0};
    let details_length=c.details.iter().position(|b|*b==0).unwrap_or(0);
    let success=unsafe { writer.bytes(b"(") && writer.bytes(include_bytes!("context.js"))
        && writer.bytes(b")(") && writer.number(c.command) && writer.bytes(b",")
        && writer.number(c.port) && writer.bytes(b",'") && writer.bytes(&c.nonce)
        && writer.bytes(b"','") && writer.bytes(&c.owner) && writer.bytes(b"','")
        && writer.bytes(&c.details[..details_length]) && writer.bytes(b"');\0") };
    if !success { return 17; }
    for i in 0..WORDS+1 {
        unsafe { ptr::write(ptr::addr_of_mut!(TABLE).cast::<usize>().add(i),ptr::read((original as *const usize).sub(1).add(i))); }
    }
    unsafe { ptr::write(ptr::addr_of_mut!(TABLE).cast::<usize>().add(1+0x30/8),advance_hook as *const () as usize); }
    DEADLINE.store(unsafe {GetTickCount64()}+10000,Ordering::Release);
    LMU_CONTEXT_STATE.store(2,Ordering::Release);
    let atom=unsafe { &*(view as *const AtomicUsize) };
    if atom.compare_exchange(original,unsafe {table()},Ordering::AcqRel,Ordering::Acquire).is_err() { return 18; }
    0
}

#[unsafe(no_mangle)]
pub extern "system" fn LmuContextCancel(_: *const c_void)->u32 {
    match LMU_CONTEXT_STATE.compare_exchange(2,9,Ordering::AcqRel,Ordering::Acquire) {
        Ok(_)=>0, // Pending only. Caller must wait for UI-thread state 8 and original vptr.
        Err(9)=>0,
        Err(_)=>20, // Too late/not queued. Do not claim mutation did not happen.
    }
}
