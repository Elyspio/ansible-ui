import type {
	OpenedRevision,
	PendingRevision,
	RevisionProof,
	RevisionReview,
} from "@/core/api/types";

const ES256 = -7;
const RS256 = -257;

function toBase64(bytes: ArrayBuffer | Uint8Array): string {
	return btoa(Array.from(new Uint8Array(bytes), (byte) => String.fromCharCode(byte)).join(""));
}

export function toBase64Url(bytes: ArrayBuffer | Uint8Array): string {
	return toBase64(bytes).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
}

export function fromBase64Url(text: string): Uint8Array<ArrayBuffer> {
	return Uint8Array.from(atob(text.replaceAll("-", "+").replaceAll("_", "/")), (character) =>
		character.charCodeAt(0),
	);
}

/** Browsers report a refusal, a cancellation and a timeout with the same NotAllowedError. */
export function passkeyError(error: unknown): unknown {
	return error instanceof DOMException && error.name === "NotAllowedError"
		? new Error("passkey refusée, annulée ou expirée", { cause: error })
		: error;
}

/** Base64url SHA-256, the challenge of a serialized document. */
export async function sha256(content: string): Promise<string> {
	return toBase64Url(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(content)));
}

/** Refuses content that is not the one behind the challenge: the relay may be compromised. */
export async function openReview(pending: PendingRevision): Promise<OpenedRevision> {
	if ((await sha256(pending.content)) !== pending.challenge)
		throw new Error("les modifications affichées ne correspondent pas à la demande du Rebond");
	const review = JSON.parse(pending.content) as RevisionReview & { purpose?: string };
	// The same passkey signs schedule changes: never sign one from the approval dialog.
	if (review.purpose !== "ansible-ui/approve-revision/v1")
		throw new Error("la demande ne concerne pas une révision");
	return { ...pending, review };
}

/** A renewal only changes the expiry and the nonce. */
export function sameReview(a: RevisionReview, b: RevisionReview): boolean {
	const read = ({ revision, base, changes }: RevisionReview) =>
		JSON.stringify([revision, base, changes]);
	return read(a) === read(b);
}

/**
 * Signs the current challenge of the Rebond, only for the review the operator read.
 * The Rebond alone verifies the result.
 */
export async function signApproval(
	reviewed: RevisionReview,
	pending: OpenedRevision | null,
): Promise<RevisionProof> {
	if (!pending || !sameReview(reviewed, pending.review))
		throw new Error("la révision ou ses modifications ont changé, relisez-les");
	return signChallenge(pending.challenge, pending);
}

/** Asks for one of the passkeys enrolled on the Rebond, with user verification. */
export async function signChallenge(
	challenge: string,
	{ relyingPartyId, credentialIds }: Pick<PendingRevision, "relyingPartyId" | "credentialIds">,
): Promise<RevisionProof> {
	if (!credentialIds.length || !relyingPartyId)
		throw new Error("aucune passkey enregistrée sur le Rebond");
	const credential = (await navigator.credentials.get({
		publicKey: {
			challenge: fromBase64Url(challenge),
			rpId: relyingPartyId,
			allowCredentials: credentialIds.map((id) => ({
				type: "public-key",
				id: fromBase64Url(id),
			})),
			userVerification: "required",
			timeout: 120_000,
		},
	})) as PublicKeyCredential | null;
	if (!credential) throw new Error("aucune passkey sélectionnée");
	const response = credential.response as AuthenticatorAssertionResponse;
	return {
		challenge,
		credentialId: toBase64Url(credential.rawId),
		clientData: toBase64Url(response.clientDataJSON),
		authenticatorData: toBase64Url(response.authenticatorData),
		signature: toBase64Url(response.signature),
	};
}

// COSE_Key of an ES256 credential up to its x coordinate, and the matching SubjectPublicKeyInfo header.
const COSE_ES256 = [0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20];
const COSE_Y = [0x22, 0x58, 0x20];
const SPKI_P256 = [
	0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01, 0x06, 0x08, 0x2a,
	0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
];

/** Reads an ES256 key from the attestation: some password managers lack getPublicKey or return a COSE key from it. */
export function publicKeyFromAttestation(attestation: Uint8Array): Uint8Array | null {
	const matches = (expected: number[], offset: number) =>
		expected.every((byte, index) => attestation[offset + index] === byte);
	for (let start = 0; start < attestation.length; start++) {
		const x = start + COSE_ES256.length;
		const y = x + 32 + COSE_Y.length;
		if (matches(COSE_ES256, start) && matches(COSE_Y, x + 32) && y + 32 <= attestation.length)
			return Uint8Array.from([
				...SPKI_P256,
				...attestation.slice(x, x + 32),
				...attestation.slice(y, y + 32),
			]);
	}
	return null;
}

export interface EnrolledPasskey {
	Id: string;
	PublicKey: string;
}

/** Creates a passkey dedicated to approvals. The operator installs the result on the Rebond by hand. */
export async function createApprovalPasskey(operator: string): Promise<EnrolledPasskey> {
	const credential = (await navigator.credentials.create({
		publicKey: {
			// Nothing verifies this registration: trust comes from the manual installation.
			challenge: crypto.getRandomValues(new Uint8Array(32)),
			rp: { id: window.location.hostname, name: "Ansible UI" },
			user: {
				id: crypto.getRandomValues(new Uint8Array(16)),
				name: `${operator} (approbation)`,
				displayName: `${operator} (approbation)`,
			},
			pubKeyCredParams: [
				{ type: "public-key", alg: ES256 },
				{ type: "public-key", alg: RS256 },
			],
			authenticatorSelection: { userVerification: "required", residentKey: "preferred" },
			attestation: "none",
			timeout: 120_000,
		},
	})) as PublicKeyCredential | null;
	if (!credential) throw new Error("aucune passkey créée");
	const response = credential.response as AuthenticatorAttestationResponse;
	const key =
		publicKeyFromAttestation(new Uint8Array(response.attestationObject)) ??
		(typeof response.getPublicKey === "function" ? response.getPublicKey() : null);
	if (!key) throw new Error("ce gestionnaire de passkeys ne fournit pas de clé publique lisible");
	return { Id: toBase64Url(credential.rawId), PublicKey: toBase64(key) };
}
