#!/usr/bin/env bash
set -euo pipefail

site=/etc/nginx/conf.d/dauthau.conf
template=${HOME}/apps/dauthau/deploy/nginx/dauthau.conf.example
frontend=dauthau.plasma.vn
api=api-dauthau.plasma.vn
cert_dir=/etc/letsencrypt/live/dauthau.plasma.vn
certificate=$cert_dir/fullchain.pem
key=$cert_dir/privkey.pem
origin_ca=0
case ${1:-} in
    --origin-ca) origin_ca=1 ;;
    '') ;;
    *) printf '%s\n' 'Usage: enable-https.sh [--origin-ca]' >&2; exit 2 ;;
esac

sudo -v
curl -fsS --max-time 10 -o /dev/null http://127.0.0.1:8090/
curl -fsS --max-time 10 http://127.0.0.1:5083/health
printf '\n'

cert_works() {
    sudo test -s "$key" &&
    sudo openssl verify -verify_hostname "$frontend" -untrusted "$cert_dir/chain.pem" "$cert_dir/cert.pem" >/dev/null 2>&1 &&
    sudo openssl verify -verify_hostname "$api" -untrusted "$cert_dir/chain.pem" "$cert_dir/cert.pem" >/dev/null 2>&1 &&
    sudo openssl x509 -checkend 86400 -noout -in "$cert_dir/cert.pem" >/dev/null 2>&1
}

candidate=$(mktemp)
ca_file=$(mktemp)
trap 'rm -f -- "$candidate" "$ca_file"' EXIT
origin_tls=()

if (( origin_ca )); then
    cert_dir=/etc/nginx/tls/dauthau.plasma.vn
    certificate=$cert_dir/origin.pem
    key=$cert_dir/origin.key
    csr=$cert_dir/origin.csr
    sudo install -d -m 0700 -- "$cert_dir"
    if ! sudo test -s "$key"; then
        sudo sh -c 'umask 077; openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$1"' -- "$key"
    fi
    curl -fsS --max-time 25 -o "$ca_file" https://developers.cloudflare.com/ssl/static/origin_ca_rsa_root.pem
    if sudo test -s "$certificate"; then
        sudo cat "$certificate" > "$candidate"
    else
        sudo openssl req -new -key "$key" -out "$csr" -subj "/CN=$frontend" \
            -addext "subjectAltName=DNS:$frontend,DNS:$api"
        printf '%s\n' 'Cloudflare > plasma.vn > SSL/TLS > Origin Server > Create Certificate > Use my private key and CSR.' \
            "Copy only the public CSR below and select exactly $frontend and $api."
        sudo cat "$csr"
        printf '%s\n' 'Paste the signed Origin Certificate here, including BEGIN and END CERTIFICATE. Press Enter after the last line.'
        last_line=
        while IFS= read -r line; do
            line=${line%$'\r'}
            printf '%s\n' "$line" >> "$candidate"
            if [[ "$line" == '-----END CERTIFICATE-----' ]]; then last_line=$line; break; fi
        done
        [[ -n $last_line ]] || { printf '%s\n' 'The certificate paste was incomplete.' >&2; exit 1; }
    fi
    openssl verify -CAfile "$ca_file" -verify_hostname "$frontend" "$candidate"
    openssl verify -CAfile "$ca_file" -verify_hostname "$api" "$candidate"
    if [[ $(openssl x509 -in "$candidate" -pubkey -noout) != $(sudo openssl pkey -in "$key" -pubout) ]]; then
        printf '%s\n' 'The signed certificate does not match the private key on this server.' >&2
        exit 1
    fi
    sudo install -m 0644 -- "$candidate" "$certificate"
    origin_tls=(--cacert "$ca_file")
elif ! cert_works; then
    printf '%s\n' 'Add each TXT record in Cloudflare and verify the exact value on public DNS before pressing Enter.'
    sudo certbot certonly --manual --preferred-challenges dns \
        --cert-name "$frontend" -d "$frontend" -d "$api"
fi
if (( ! origin_ca )) && ! cert_works; then
    printf '%s\n' 'The certificate for both DauThau names could not be verified.' >&2
    exit 1
fi

existing=0
if sudo test -e "$site"; then
    existing=1
    if sudo test -L "$site"; then
        printf '%s\n' 'The Nginx configuration is a symlink. Check the intended file before editing.' >&2
        exit 1
    fi
    sudo cat "$site" > "$candidate"
else
    cp "$template" "$candidate"
fi

# Only adjust the dedicated site file and preserve its routing directives.
awk -v frontend="$frontend;" -v api="$api;" '
    $1 == "server_name" {
        if (NF != 2 || ($2 != frontend && $2 != api)) bad=1;
        names[$2]++;
    }
    $1 == "ssl_certificate" { cert++ }
    $1 == "ssl_certificate_key" { key++ }
    END { exit (bad || names[frontend] != 1 || names[api] != 1 || cert != 2 || key != 2) }
' "$candidate" || { printf '%s\n' 'Unexpected server names or certificate directives in the DauThau site file.' >&2; exit 1; }

sed -i -E \
    -e "s|^([[:space:]]*ssl_certificate[[:space:]]+).*$|\1$certificate;|" \
    -e "s|^([[:space:]]*ssl_certificate_key[[:space:]]+).*$|\1$key;|" "$candidate"

backup="$site.bak.$(date +%Y%m%d-%H%M%S)"
if (( existing )); then sudo cp -a -- "$site" "$backup"; fi
rollback() {
    if (( existing )); then sudo cp -a -- "$backup" "$site"; else sudo rm -f -- "$site"; fi
}
sudo install -m 0644 -- "$candidate" "$site"
if ! sudo nginx -t || ! sudo systemctl reload nginx; then
    rollback
    printf '%s\n' 'Nginx rejected the update. The prior site file was restored.' >&2
    exit 1
fi

curl -fsS --max-time 15 "${origin_tls[@]}" --resolve "$frontend:443:127.0.0.1" -o /dev/null -w 'Origin frontend %{http_code}\n' "https://$frontend/"
curl -fsS --max-time 15 "${origin_tls[@]}" --resolve "$api:443:127.0.0.1" "https://$api/health"
printf '\n'
curl -fsS --max-time 15 -o /dev/null -w 'Cloudflare frontend %{http_code}\n' "https://$frontend/"
curl -fsS --max-time 15 "https://$api/health"
printf '\n'
