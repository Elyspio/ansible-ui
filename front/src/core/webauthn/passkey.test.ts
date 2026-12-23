import { afterEach, expect, it, vi } from "vite-plus/test";
import type { PendingRevision } from "@/core/api/types";
import {
	fromBase64Url,
	openReview,
	publicKeyFromAttestation,
	signApproval,
	toBase64Url,
} from "./passkey";

afterEach(() => vi.unstubAllGlobals());

const pending: PendingRevision = {
	content: "{}",
	challenge: "-_8",
	relyingPartyId: "ansible.example.org",
	credentialIds: ["AQI"],
	error: null,
};

it("round-trips base64url without padding", () => {
	expect(toBase64Url(Uint8Array.from([0xfb, 0xff]))).toBe("-_8");
	expect([...fromBase64Url("-_8")]).toEqual([0xfb, 0xff]);
});

it("asks for user verification with the enrolled passkey and relays the assertion", async () => {
	const get = vi.fn().mockResolvedValue({
		rawId: Uint8Array.from([1, 2]).buffer,
		response: {
			clientDataJSON: Uint8Array.from([3]).buffer,
			authenticatorData: Uint8Array.from([4]).buffer,
			signature: Uint8Array.from([5]).buffer,
		},
	});
	vi.stubGlobal("navigator", { credentials: { get } });

	expect(await signApproval(pending)).toEqual({
		challenge: "-_8",
		credentialId: "AQI",
		clientData: "Aw",
		authenticatorData: "BA",
		signature: "BQ",
	});
	const publicKey = (get.mock.calls[0][0] as { publicKey: PublicKeyCredentialRequestOptions })
		.publicKey;
	expect(publicKey).toMatchObject({ rpId: "ansible.example.org", userVerification: "required" });
	expect(publicKey.challenge).toEqual(Uint8Array.from([0xfb, 0xff]));
	expect(publicKey.allowCredentials).toEqual([
		{ type: "public-key", id: Uint8Array.from([1, 2]) },
	]);
});

it("opens only the review hashed in the challenge", async () => {
	const content = '{"revision":"b","diff":"é"}';
	const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(content));
	const challenge = toBase64Url(hash);
	expect(await openReview({ content, challenge })).toMatchObject({ revision: "b" });
	await expect(openReview({ content: content.replace("b", "c"), challenge })).rejects.toThrow(
		"ne correspondent pas",
	);
});

it("does not prompt when the Rebond has no passkey", async () => {
	await expect(signApproval({ ...pending, credentialIds: [] })).rejects.toThrow("aucune passkey");
});

it("extracts an importable P-256 key from an attestation", async () => {
	const { publicKey } = await crypto.subtle.generateKey(
		{ name: "ECDSA", namedCurve: "P-256" },
		true,
		["sign", "verify"],
	);
	const raw = new Uint8Array(await crypto.subtle.exportKey("raw", publicKey));
	const attestation = new Uint8Array(12 + 32 + 3 + 32);
	attestation.set([9, 9, 0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20]);
	attestation.set(raw.subarray(1, 33), 12);
	attestation.set([0x22, 0x58, 0x20], 44);
	attestation.set(raw.subarray(33), 47);

	const spki = new Uint8Array(await crypto.subtle.exportKey("spki", publicKey));
	expect(publicKeyFromAttestation(attestation)).toEqual(spki);
	expect(publicKeyFromAttestation(attestation.slice(0, -1))).toBeNull();
});
