import { dockerAccount } from './docker';

// Only an authenticated sync may grant the server this role. Never persist it
// as a user preference. The timestamp is calculated on this device.
let owner = '';
let expires = 0;

export function setFeedRecorder(account = '', until = 0) {
    owner = account;
    expires = Math.min(until, Date.now() + 150000);
}

export function usesDockerSession(account) {
    return !!account && account === (window.vrcxMobile ? window.vrcxMobile.serverAccount : dockerAccount.value);
}

export function serverRecordsFeed(account) {
    // Docker is authoritative for the lifetime of a paired session, including
    // initial store hydration, reconnects and periods between successful syncs.
    return usesDockerSession(account) || (!!account && account === owner && Date.now() < expires);
}
