import { afterEach, expect, it, vi } from "vite-plus/test";
import type { OpenedRevision } from "@/core/api/types";
import {
	createApprovalPasskey,
	fromBase64Url,
	openReview,
	publicKeyFromAttestation,
	sha256,
	signApproval,
	toBase64Url,
} from "./passkey";

afterEach(() => vi.unstubAllGlobals());

const review = { revision: "b", base: "a", changes: null };
const pending: OpenedRevision = {
	review,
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

	expect(await signApproval(review, pending)).toEqual({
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

it("opens only the review hashed in the challenge and keeps that challenge", async () => {
	const content =
		'{"purpose":"ansible-ui/approve-revision/v1","revision":"b","challenge":"forged","note":"é"}';
	const challenge = await sha256(content);
	const opened = await openReview({ ...pending, content, challenge });
	expect([opened.review.revision, opened.challenge]).toEqual(["b", challenge]);
	await expect(
		openReview({ ...pending, content: content.replace("b", "c"), challenge }),
	).rejects.toThrow("ne correspondent pas");

	const schedule = '{"purpose":"ansible-ui/change-schedule/v1","revision":"b","base":"a"}';
	await expect(
		openReview({ ...pending, content: schedule, challenge: await sha256(schedule) }),
	).rejects.toThrow("ne concerne pas une révision");
});

it("never signs changes the operator did not read", async () => {
	const get = vi.fn();
	vi.stubGlobal("navigator", { credentials: { get } });
	const changes = { commits: [], files: [], otherFiles: 0, diff: "+other", truncated: false };
	const swapped = { ...pending, review: { ...review, changes } };
	await expect(signApproval(review, swapped)).rejects.toThrow("relisez-les");
	await expect(signApproval(review, null)).rejects.toThrow("relisez-les");
	expect(get).not.toHaveBeenCalled();
});

it("does not prompt when the Rebond has no passkey", async () => {
	await expect(signApproval(review, { ...pending, credentialIds: [] })).rejects.toThrow(
		"aucune passkey",
	);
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

	// Some password managers return the COSE key instead of the SubjectPublicKeyInfo.
	const create = vi.fn().mockResolvedValue({
		rawId: Uint8Array.from([1, 2]).buffer,
		response: {
			attestationObject: attestation.buffer,
			getPublicKey: () => attestation.slice(2).buffer,
		},
	});
	vi.stubGlobal("navigator", { credentials: { create } });
	vi.stubGlobal("window", { location: { hostname: "ansible.example.org" } });
	expect(await createApprovalPasskey("operator")).toEqual({
		Id: "AQI",
		PublicKey: btoa(String.fromCharCode(...spki)),
	});
});
