#include "certificate/LuaCertificateBcrypt.h"
#include <openssl/bn.h>
#include <openssl/sha.h>
#include <stdint.h>
#include <string.h>
#include <vector>

// Blowfish keeps its initial state in the hexadecimal digits of pi, so the tables are
// computed once from pi instead of being pasted in as 1042 constants. The result is
// checked against the first and last well-known entries.

#define BLOWFISH_ROUNDS     16
#define BLOWFISH_PARRAY     (BLOWFISH_ROUNDS + 2)
#define BLOWFISH_SBOX_WORDS 256
#define BCRYPT_WORDS        8
#define BCRYPT_HASH_SIZE    (BCRYPT_WORDS * 4)

typedef struct BlowfishState {
	uint32_t p[BLOWFISH_PARRAY];
	uint32_t s[4][BLOWFISH_SBOX_WORDS];
} BlowfishState;

typedef struct BlowfishTables {
	BlowfishState state;
	bool          valid;
} BlowfishTables;

// 2^bits * arctan(1 / x), by the Gregory series.
static BIGNUM* ArctanInverse(unsigned int x, int bits) {
	BIGNUM* sum  = BN_new();
	BIGNUM* term = BN_new();
	BIGNUM* part = BN_new();
	if (!sum || !term || !part) {
		BN_free(sum);
		BN_free(term);
		BN_free(part);
		return NULL;
	}

	BN_zero(term);
	BN_set_bit(term, bits);
	BN_div_word(term, x);
	BN_copy(sum, term);

	BN_ULONG xSquared = (BN_ULONG)x * x;
	bool     subtract = true;
	for (BN_ULONG divisor = 3; ; divisor += 2) {
		BN_div_word(term, xSquared);
		if (BN_is_zero(term))
			break;
		BN_copy(part, term);
		BN_div_word(part, divisor);
		if (subtract)
			BN_sub(sum, sum, part);
		else
			BN_add(sum, sum, part);
		subtract = !subtract;
	}

	BN_free(term);
	BN_free(part);
	return sum;
}

static BlowfishTables BuildBlowfishTables() {
	BlowfishTables tables;
	memset(&tables, 0, sizeof(tables));

	const int words = BLOWFISH_PARRAY + 4 * BLOWFISH_SBOX_WORDS;
	const int bits  = words * 32 + 64;

	// pi = 16 * arctan(1/5) - 4 * arctan(1/239)
	BIGNUM* fifth  = ArctanInverse(5, bits);
	BIGNUM* big    = ArctanInverse(239, bits);
	BIGNUM* three  = BN_new();
	if (!fifth || !big || !three) {
		BN_free(fifth);
		BN_free(big);
		BN_free(three);
		return tables;
	}
	BN_lshift(fifth, fifth, 4);
	BN_lshift(big, big, 2);
	BN_sub(fifth, fifth, big);

	BN_zero(three);
	BN_set_bit(three, bits);
	BN_mul_word(three, 3);
	BN_sub(fifth, fifth, three);

	std::vector<unsigned char> digits(bits / 8);
	if (BN_bn2binpad(fifth, digits.data(), (int)digits.size()) > 0) {
		const unsigned char* cursor = digits.data();
		uint32_t* target[] = { tables.state.p, &tables.state.s[0][0] };
		const int counts[] = { BLOWFISH_PARRAY, 4 * BLOWFISH_SBOX_WORDS };
		for (int block = 0; block < 2; block++) {
			for (int i = 0; i < counts[block]; i++) {
				target[block][i] = ((uint32_t)cursor[0] << 24) | ((uint32_t)cursor[1] << 16) | ((uint32_t)cursor[2] << 8) | cursor[3];
				cursor += 4;
			}
		}
		tables.valid = tables.state.p[0] == 0x243F6A88u
			&& tables.state.s[0][0] == 0xD1310BA6u
			&& tables.state.s[3][BLOWFISH_SBOX_WORDS - 1] == 0x3AC372E6u;
	}

	BN_free(fifth);
	BN_free(big);
	BN_free(three);
	return tables;
}

static const BlowfishTables& GetBlowfishTables() {
	static const BlowfishTables blowfishTables = BuildBlowfishTables();
	return blowfishTables;
}

// Blowfish

static uint32_t BlowfishF(const BlowfishState* c, uint32_t x) {
	return ((c->s[0][x >> 24] + c->s[1][(x >> 16) & 0xff]) ^ c->s[2][(x >> 8) & 0xff]) + c->s[3][x & 0xff];
}

static void BlowfishEncipher(const BlowfishState* c, uint32_t* xl, uint32_t* xr) {
	uint32_t left  = *xl ^ c->p[0];
	uint32_t right = *xr;
	for (int round = 1; round <= BLOWFISH_ROUNDS; round += 2) {
		right ^= BlowfishF(c, left) ^ c->p[round];
		left  ^= BlowfishF(c, right) ^ c->p[round + 1];
	}
	*xl = right ^ c->p[BLOWFISH_ROUNDS + 1];
	*xr = left;
}

static uint32_t BlowfishStreamToWord(const unsigned char* data, size_t length, size_t* position) {
	uint32_t word = 0;
	size_t   j    = *position;
	for (int i = 0; i < 4; i++, j++) {
		if (j >= length)
			j = 0;
		word = (word << 8) | data[j];
	}
	*position = j;
	return word;
}

static void BlowfishExpandZeroState(BlowfishState* c, const unsigned char* key, size_t keyLength) {
	size_t position = 0;
	for (int i = 0; i < BLOWFISH_PARRAY; i++)
		c->p[i] ^= BlowfishStreamToWord(key, keyLength, &position);

	uint32_t left  = 0;
	uint32_t right = 0;
	for (int i = 0; i < BLOWFISH_PARRAY; i += 2) {
		BlowfishEncipher(c, &left, &right);
		c->p[i]     = left;
		c->p[i + 1] = right;
	}
	for (int box = 0; box < 4; box++) {
		for (int k = 0; k < BLOWFISH_SBOX_WORDS; k += 2) {
			BlowfishEncipher(c, &left, &right);
			c->s[box][k]     = left;
			c->s[box][k + 1] = right;
		}
	}
}

static void BlowfishExpandState(
	BlowfishState* c, const unsigned char* data, size_t dataLength, const unsigned char* key, size_t keyLength) {
	size_t position = 0;
	for (int i = 0; i < BLOWFISH_PARRAY; i++)
		c->p[i] ^= BlowfishStreamToWord(key, keyLength, &position);

	position = 0;
	uint32_t left  = 0;
	uint32_t right = 0;
	for (int i = 0; i < BLOWFISH_PARRAY; i += 2) {
		left  ^= BlowfishStreamToWord(data, dataLength, &position);
		right ^= BlowfishStreamToWord(data, dataLength, &position);
		BlowfishEncipher(c, &left, &right);
		c->p[i]     = left;
		c->p[i + 1] = right;
	}
	for (int box = 0; box < 4; box++) {
		for (int k = 0; k < BLOWFISH_SBOX_WORDS; k += 2) {
			left  ^= BlowfishStreamToWord(data, dataLength, &position);
			right ^= BlowfishStreamToWord(data, dataLength, &position);
			BlowfishEncipher(c, &left, &right);
			c->s[box][k]     = left;
			c->s[box][k + 1] = right;
		}
	}
}

// bcrypt_pbkdf

static void BcryptHash(const unsigned char* sha2Password, const unsigned char* sha2Salt, unsigned char* out) {
	BlowfishState state = GetBlowfishTables().state;
	BlowfishExpandState(&state, sha2Salt, SHA512_DIGEST_LENGTH, sha2Password, SHA512_DIGEST_LENGTH);
	for (int i = 0; i < 64; i++) {
		BlowfishExpandZeroState(&state, sha2Salt, SHA512_DIGEST_LENGTH);
		BlowfishExpandZeroState(&state, sha2Password, SHA512_DIGEST_LENGTH);
	}

	static const unsigned char magic[BCRYPT_HASH_SIZE + 1] = "OxychromaticBlowfishSwatDynamite";
	uint32_t data[BCRYPT_WORDS];
	size_t   position = 0;
	for (int i = 0; i < BCRYPT_WORDS; i++)
		data[i] = BlowfishStreamToWord(magic, BCRYPT_HASH_SIZE, &position);
	for (int round = 0; round < 64; round++) {
		for (int i = 0; i < BCRYPT_WORDS; i += 2)
			BlowfishEncipher(&state, &data[i], &data[i + 1]);
	}

	for (int i = 0; i < BCRYPT_WORDS; i++) {
		out[4 * i + 3] = (unsigned char)((data[i] >> 24) & 0xff);
		out[4 * i + 2] = (unsigned char)((data[i] >> 16) & 0xff);
		out[4 * i + 1] = (unsigned char)((data[i] >> 8) & 0xff);
		out[4 * i + 0] = (unsigned char)(data[i] & 0xff);
	}
}

bool CertificateBcryptPbkdf(
	const unsigned char* password, size_t passwordLength,
	const unsigned char* salt, size_t saltLength,
	unsigned char* key, size_t keyLength,
	unsigned int rounds) {
	if (!GetBlowfishTables().valid)
		return false;
	if (rounds < 1 || passwordLength == 0 || saltLength == 0 || keyLength == 0 || keyLength > BCRYPT_HASH_SIZE * BCRYPT_HASH_SIZE)
		return false;

	unsigned char sha2Password[SHA512_DIGEST_LENGTH];
	unsigned char sha2Salt[SHA512_DIGEST_LENGTH];
	unsigned char out[BCRYPT_HASH_SIZE];
	unsigned char hashed[BCRYPT_HASH_SIZE];
	SHA512(password, passwordLength, sha2Password);

	std::vector<unsigned char> countSalt(saltLength + 4);
	memcpy(countSalt.data(), salt, saltLength);

	size_t stride    = (keyLength + BCRYPT_HASH_SIZE - 1) / BCRYPT_HASH_SIZE;
	size_t amount    = (keyLength + stride - 1) / stride;
	size_t remaining = keyLength;

	for (uint32_t count = 1; remaining > 0; count++) {
		countSalt[saltLength + 0] = (unsigned char)((count >> 24) & 0xff);
		countSalt[saltLength + 1] = (unsigned char)((count >> 16) & 0xff);
		countSalt[saltLength + 2] = (unsigned char)((count >> 8) & 0xff);
		countSalt[saltLength + 3] = (unsigned char)(count & 0xff);

		SHA512(countSalt.data(), countSalt.size(), sha2Salt);
		BcryptHash(sha2Password, sha2Salt, hashed);
		memcpy(out, hashed, sizeof(out));

		for (unsigned int round = 1; round < rounds; round++) {
			SHA512(hashed, sizeof(hashed), sha2Salt);
			BcryptHash(sha2Password, sha2Salt, hashed);
			for (size_t j = 0; j < sizeof(out); j++)
				out[j] ^= hashed[j];
		}

		size_t take = amount < remaining ? amount : remaining;
		size_t used = 0;
		for (; used < take; used++) {
			size_t destination = used * stride + (count - 1);
			if (destination >= keyLength)
				break;
			key[destination] = out[used];
		}
		remaining -= used;
	}
	return true;
}
