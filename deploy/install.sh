#!/bin/bash
set -euo pipefail

# eMail Server - Automated Installer for Debian
# Usage: sudo bash install.sh <mail_hostname> <admin_email> <admin_password>

MAIL_HOSTNAME="${1:?Usage: $0 <mail_hostname> <admin_email> <admin_password>}"
ADMIN_EMAIL="${2:?Provide admin email}"
ADMIN_PASSWORD="${3:?Provide admin password}"
ADMIN_LOCAL=$(echo "$ADMIN_EMAIL" | cut -d@ -f1)
ADMIN_DOMAIN=$(echo "$ADMIN_EMAIL" | cut -d@ -f2)
SERVER_IP=$(curl -s ifconfig.me)

echo "=== eMail Server Installer ==="
echo "Hostname: $MAIL_HOSTNAME"
echo "Admin: $ADMIN_EMAIL"
echo "Server IP: $SERVER_IP"
echo ""

# 1. System packages
echo ">>> Installing system packages..."
apt-get update
apt-get install -y \
    postgresql \
    nginx \
    certbot \
    python3-certbot-nginx \
    curl \
    wget \
    ufw

# 2. Install .NET 9 Runtime
echo ">>> Installing .NET 9..."
wget https://dot.net/v1/dotnet-install.sh -O /tmp/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
/tmp/dotnet-install.sh --channel 9.0 --runtime aspnetcore --install-dir /usr/share/dotnet
ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet

# 3. Create email system user
echo ">>> Creating email user..."
useradd --system --shell /bin/false --home /opt/email --create-home email || true

# 4. PostgreSQL setup
echo ">>> Setting up PostgreSQL..."
sudo -u postgres psql -c "CREATE USER email WITH PASSWORD 'email';" 2>/dev/null || true
sudo -u postgres psql -c "CREATE DATABASE email OWNER email;" 2>/dev/null || true

# 5. Create directories
echo ">>> Creating directories..."
mkdir -p /opt/email/daemon /opt/email/api /opt/email/web /data/mailboxes /data/outbound /data/keys
chown -R email:email /opt/email /data/mailboxes /data/outbound /data/keys

# 6. Firewall
echo ">>> Configuring firewall..."
ufw allow 22/tcp
ufw allow 25/tcp
ufw allow 80/tcp
ufw allow 443/tcp
ufw allow 587/tcp
ufw allow 993/tcp
ufw --force enable

# 7. TLS certificate
echo ">>> Obtaining TLS certificate..."
certbot certonly --nginx -d "$MAIL_HOSTNAME" --non-interactive --agree-tos --email "$ADMIN_EMAIL" || true

# Copy cert for IMAP/SMTP TLS
mkdir -p /etc/ssl/private
if [ -f "/etc/letsencrypt/live/$MAIL_HOSTNAME/fullchain.pem" ]; then
    cp "/etc/letsencrypt/live/$MAIL_HOSTNAME/fullchain.pem" /etc/ssl/certs/mail.pem
    cp "/etc/letsencrypt/live/$MAIL_HOSTNAME/privkey.pem" /etc/ssl/private/mail.key
    chown email:email /etc/ssl/certs/mail.pem /etc/ssl/private/mail.key
fi

# 8. Application config
echo ">>> Creating application config..."
cat > /opt/email/appsettings.Production.json << EOF
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=localhost;Database=email;Username=email;Password=email"
  },
  "Maildir": {
    "BasePath": "/data/mailboxes"
  },
  "Imap": {
    "Port": 993,
    "UseTls": true,
    "CertPath": "/etc/ssl/certs/mail.pem",
    "KeyPath": "/etc/ssl/private/mail.key"
  },
  "SmtpRelay": {
    "Enabled": false,
    "Host": "",
    "Port": 587,
    "Username": "",
    "Password": "",
    "UseTls": true
  },
  "Serilog": {
    "MinimumLevel": "Information"
  }
}
EOF
cp /opt/email/appsettings.Production.json /opt/email/daemon/appsettings.Production.json
cp /opt/email/appsettings.Production.json /opt/email/api/appsettings.Production.json
cp /opt/email/appsettings.Production.json /opt/email/web/appsettings.Production.json
chown -R email:email /opt/email

# 9. Nginx
echo ">>> Configuring nginx..."
sed "s/mail.example.com/$MAIL_HOSTNAME/g" /opt/email/deploy/nginx.conf > /etc/nginx/sites-available/email
ln -sf /etc/nginx/sites-available/email /etc/nginx/sites-enabled/email
rm -f /etc/nginx/sites-enabled/default
nginx -t && systemctl reload nginx

# 10. Systemd services
echo ">>> Installing systemd services..."
cp /opt/email/deploy/email-daemon.service /etc/systemd/system/
cp /opt/email/deploy/email-api.service /etc/systemd/system/
cp /opt/email/deploy/email-web.service /etc/systemd/system/
systemctl daemon-reload
systemctl enable email-daemon email-api email-web
systemctl start email-daemon email-api email-web

# 11. Wait for services to start and initialize DB
echo ">>> Waiting for services to initialize..."
sleep 5

# 12. Create initial domain and admin user via API
echo ">>> Creating initial domain and admin user..."
# The services auto-migrate on start. We can insert directly via psql.
sudo -u postgres psql email << SQL
INSERT INTO "Domains" ("Name", "DkimPrivateKey", "DkimPublicKey", "DkimSelector", "RegistrationOpen", "QuotaBytes", "CreatedAt")
VALUES ('$ADMIN_DOMAIN', '', '', 'default', true, 1073741824, NOW())
ON CONFLICT DO NOTHING;
SQL

echo ""
echo "=== Installation Complete ==="
echo ""
echo "Next steps:"
echo "1. Publish your .NET apps:"
echo "   dotnet publish src/eMail.Daemon -c Release -o /opt/email/daemon"
echo "   dotnet publish src/eMail.Api -c Release -o /opt/email/api"
echo "   dotnet publish src/eMail.Web -c Release -o /opt/email/web"
echo ""
echo "2. Create your admin user via the API or register at https://$MAIL_HOSTNAME/register/$ADMIN_DOMAIN"
echo ""
echo "3. Add these DNS records for $ADMIN_DOMAIN:"
echo "   MX   $ADMIN_DOMAIN -> mail.$ADMIN_DOMAIN (priority 10)"
echo "   A    mail.$ADMIN_DOMAIN -> $SERVER_IP"
echo "   TXT  $ADMIN_DOMAIN -> \"v=spf1 ip4:$SERVER_IP -all\""
echo "   TXT  _dmarc.$ADMIN_DOMAIN -> \"v=DMARC1; p=quarantine; rua=mailto:postmaster@$ADMIN_DOMAIN\""
echo "   (DKIM record will be generated after creating the domain via API)"
echo ""
echo "4. Set PTR record for $SERVER_IP -> $MAIL_HOSTNAME (in DigitalOcean control panel)"
echo ""
echo "5. Restart services: systemctl restart email-daemon email-web"
