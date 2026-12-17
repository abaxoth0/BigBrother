#!/bin/sh
set -eu
umask 077
: "${BB_MATRIX_HOST:?set BB_MATRIX_HOST to the test host address}"
for file in ca.key leaf.key; do
    if test -e "$file"; then
        echo "Existing fixture key $file" >&2
        exit 1
    fi
done
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -subj '/CN=Shared IP qualification temporary CA' -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' -addext 'keyUsage=critical,keyCertSign,cRLSign' -keyout ca.key -out ca.pem
openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -keyout leaf.key -subj '/CN=allow.bbqual.test' -out leaf.csr
openssl x509 -req -in leaf.csr -CA ca.pem -CAkey ca.key -CAcreateserial -days 2 -extfile /dev/stdin -out leaf.pem <<CERT
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature
extendedKeyUsage=serverAuth
subjectAltName=DNS:allow.bbqual.test,DNS:deny.bbqual.test,IP:$BB_MATRIX_HOST
CERT
openssl x509 -in ca.pem -outform DER -out ca.cer
openssl x509 -in leaf.pem -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | openssl base64 >spki.txt
