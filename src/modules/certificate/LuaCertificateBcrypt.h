#pragma once
#include <stddef.h>

// bcrypt_pbkdf as OpenSSH uses it to derive the key and IV of an encrypted private key.
// Returns false for empty inputs, zero rounds, a key longer than 1024 bytes, or when the
// Blowfish tables could not be built.
bool CertificateBcryptPbkdf(
	const unsigned char* password, size_t passwordLength,
	const unsigned char* salt, size_t saltLength,
	unsigned char* key, size_t keyLength,
	unsigned int rounds);
