#[allow(dead_code)]
#[path = "../src/mailler_smtp.rs"]
mod smtp;

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let path = std::env::args()
        .nth(1)
        .ok_or("usage: smtp_smoke <config.json>")?;
    let config: serde_json::Value = serde_json::from_slice(&std::fs::read(path)?)?;
    let transport = smtp::Transport::from_config(&config)
        .map_err(|error| error.to_string())?
        .ok_or("missing smtp config")?;
    let from = std::env::var("SMTP_FROM").unwrap_or_else(|_| "sender@example.test".into());
    let recipient = std::env::var("SMTP_TO").unwrap_or_else(|_| "recipient@example.test".into());
    let senders = smtp::mailboxes(&from).map_err(|_| "invalid from address")?;
    let recipients = smtp::mailboxes(&recipient).map_err(|_| "invalid recipient address")?;
    if senders.len() != 1 || recipients.is_empty() {
        return Err("invalid addresses".into());
    }
    let addresses: Vec<String> = recipients.iter().map(|value| value.addr.clone()).collect();
    let message = smtp::Message {
        from: &senders[0],
        to: &recipients,
        cc: &[],
        subject: "Passi SMTP production smoke",
        text: Some("Hello from the Passi Rust SMTP transport."),
        html: Some("<p>Hello from the Passi Rust SMTP transport.</p>"),
        id: "smtp-smoke@passi.test",
    };
    let data = message.render().map_err(|_| "message render failed")?;
    transport
        .deliver(&senders[0].addr, &addresses, &data)
        .await
        .map_err(|_| "delivery failed")?;
    println!("DELIVERED");
    Ok(())
}
