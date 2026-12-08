#pragma once
#include <openssl/evp.h>
#include <string>

// The SSH wire form of the public key and its algorithm name ("ssh-ed25519", "ssh-rsa",
// "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384"). False, with the reason in *error, for
// a key SSH has no encoding for (an EC curve other than P-256 and P-384).
bool CertificateSshPublicBlob(EVP_PKEY* key, std::string* blob, std::string* algorithm, std::string* error);

// Standard base64 of the bytes, without the '=' padding when `padded` is false.
std::string CertificateSshBase64(const std::string& bytes, bool padded);

// The "-----BEGIN OPENSSH PRIVATE KEY-----" text of the key. With a password the key is
// encrypted with aes256-ctr and a bcrypt-pbkdf key.
bool CertificateSshWritePrivateKey(EVP_PKEY* key, const char* password, size_t passwordLength, std::string* text, std::string* error);

// Parses that text. NULL, with the reason in *error, when it is damaged, uses an
// unsupported cipher or key type, or needs a password that is missing or wrong.
EVP_PKEY* CertificateSshReadPrivateKey(const char* text, size_t length, const char* password, size_t passwordLength, std::string* error);
