// SPDX-License-Identifier: GPL-3.0-only
// Test-only deterministic desktop. Built as an example in an isolated, locked
// IronRDP workspace on a disposable runner. There is no operating system shell.
#![allow(unused_crate_dependencies)]

use std::num::{NonZeroU16, NonZeroUsize};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use ironrdp::connector::DesktopSize;
use ironrdp::server::{
    BitmapUpdate, Credentials, DisplayContext, DisplayUpdate, KeyboardEvent, MouseEvent, PixelFormat,
    RdpServer, RdpServerDisplay, RdpServerDisplayUpdates, RdpServerInputHandler, ServerResult, TlsIdentityCtx,
};

const WIDTH: u16 = 800;
const HEIGHT: u16 = 600;
static KEY_SEEN: AtomicBool = AtomicBool::new(false);

struct TestSurface;

impl RdpServerInputHandler for TestSurface {
    fn keyboard(&mut self, event: KeyboardEvent) {
        if matches!(event, KeyboardEvent::Pressed { code: 0x1e, .. }) {
            KEY_SEEN.store(true, Ordering::SeqCst);
        }
    }
    fn mouse(&mut self, _: MouseEvent) {}
}

#[async_trait::async_trait]
impl RdpServerDisplay for TestSurface {
    async fn size(&mut self) -> DesktopSize {
        DesktopSize { width: WIDTH, height: HEIGHT }
    }

    async fn updates(&mut self, _: DisplayContext) -> ServerResult<Box<dyn RdpServerDisplayUpdates>> {
        KEY_SEEN.store(false, Ordering::SeqCst);
        std::fs::write("rdp-active", b"1").expect("record active RDP session");
        Ok(Box::new(TestSurface))
    }
}

#[async_trait::async_trait]
impl RdpServerDisplayUpdates for TestSurface {
    async fn next_update(&mut self) -> ServerResult<Option<DisplayUpdate>> {
        tokio::time::sleep(Duration::from_millis(240)).await;
        let color: [u8; 4] = if KEY_SEEN.load(Ordering::SeqCst) {
            std::fs::write("rdp-key", b"1").expect("record key receipt");
            [24, 137, 232, 255]
        } else {
            [197, 166, 24, 255]
        };
        let data = color.repeat(usize::from(WIDTH) * usize::from(HEIGHT));
        Ok(Some(DisplayUpdate::Bitmap(BitmapUpdate {
            x: 0, y: 0,
            width: NonZeroU16::new(WIDTH).expect("width"),
            height: NonZeroU16::new(HEIGHT).expect("height"),
            stride: NonZeroUsize::new(usize::from(WIDTH) * 4).expect("stride"),
            format: PixelFormat::BgrA32,
            data: data.into(),
        })))
    }
}

// Inspect only the TPKT length and the connection-request type. Leave the
// entire request buffered for IronRDP and never store or log handshake data.
async fn request_size(socket: &tokio::net::TcpStream) -> std::io::Result<Option<usize>> {
    let mut prefix = [0_u8; 1024];
    loop {
        let count = socket.peek(&mut prefix).await?;
        if count == 0 {
            return Ok(None); // A connection-only availability check.
        }
        if count >= 6 {
            let length = usize::from(u16::from_be_bytes([prefix[2], prefix[3]]));
            if prefix[0..2] != [3, 0] || !(11..=prefix.len()).contains(&length) || prefix[5] & 0xf0 != 0xe0 {
                return Ok(None);
            }
            if count >= length {
                return Ok(Some(length));
            }
        }
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
}

#[tokio::main(flavor = "current_thread")]
async fn main() -> anyhow::Result<()> {
    anyhow::ensure!(std::env::var("RUNNER_ENVIRONMENT").as_deref() == Ok("github-hosted"));
    let identity = TlsIdentityCtx::init_from_paths(Path::new("peer.pem"), Path::new("peer-key.pem"))?;
    let mut server = RdpServer::builder()
        .with_addr(([127, 0, 0, 1], 33939))
        .with_hybrid(identity.make_acceptor()?, identity.pub_key)
        .with_input_handler(TestSurface)
        .with_display_handler(TestSurface)
        .build();
    server.set_credentials(Some(Credentials {
        username: "devuser".to_string(),
        password: std::env::var("RDPSYNC_TEST_RDP_PASSWORD")?,
        domain: None,
    }));
    let listener = tokio::net::TcpListener::bind("127.0.0.1:33939").await?;
    for _ in 0..8 {
        let (socket, _) = listener.accept().await?;
        let probe = tokio::time::timeout(Duration::from_secs(3), request_size(&socket)).await;
        if let Ok(Ok(Some(bytes))) = probe {
            std::fs::write("rdp-x224", bytes.to_string())?;
            socket.set_nodelay(true)?;
            // The test creates exactly one authenticated desktop.
            let result = server.run_connection(socket).await;
            if result.is_err() {
                std::fs::write("rdp-closed", b"1")?;
            }
            return Ok(());
        }
    }
    anyhow::bail!("No RDP request arrived on the loopback listener")
}
