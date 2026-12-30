import { computed, ref, watch } from 'vue';
import { defineStore } from 'pinia';
import { useVrcxStore } from './vrcx';

import { openExternalLink } from '../shared/utils';

import webApiService from '../services/webapi';
import { watchState } from '../services/watchState';
import { dockerAccount, dockerPaused } from '../services/docker';

export const useVrcStatusStore = defineStore('VrcStatus', () => {
    const vrcxStore = useVrcxStore();

    const vrcStatusApiUrl = 'https://status.vrchat.com/api/v2';
    const fastPollingInterval = ref(2 * 60 * 1000); // 2 minutes
    const slowPollingInterval = ref(15 * 60 * 1000); // 15 minutes

    const lastStatus = ref('');
    const lastStatusIndicator = ref('');
    const lastStatusTime = ref(null);
    const lastStatusSummary = ref('');
    const lastTimeFetched = ref(0);
    const pollingInterval = ref(0);

    const statusText = computed(() => {
        if (lastStatus.value && lastStatusSummary.value) {
            return `${lastStatus.value}: ${lastStatusSummary.value}`;
        }
        return lastStatus.value;
    });

    const hasIssue = computed(() => !!lastStatus.value);

    const isMajor = computed(() => lastStatusIndicator.value === 'major');

    /**
     * @returns {void}
     */
    function openStatusPage() {
        openExternalLink('https://status.vrchat.com');
    }

    /**
     * @returns {Promise<void>}
     */
    async function getVrcStatus() {
        // A new installation can choose Docker on the login screen. Wait until
        // the connection type is known before making even a public API request.
        if (window.vrcxMobile || dockerPaused.value || (!watchState.isLoggedIn && !dockerAccount.value)) return;
        const response = await queryStatus('status');
        if (!response) return;
        lastTimeFetched.value = Date.now();
        if (response.status !== 200) {
            console.error('Failed to fetch VRChat status', response);
            lastStatus.value = 'Failed to fetch VRC status';
            pollingInterval.value = fastPollingInterval.value; // 2 minutes
            return;
        }
        const data = JSON.parse(response.data);
        lastStatusTime.value = new Date(data.page.updated_at);
        if (data.status.description === 'All Systems Operational') {
            lastStatus.value = '';
            lastStatusIndicator.value = '';
            pollingInterval.value = slowPollingInterval.value; // 15 minutes
            return;
        }
        lastStatus.value = data.status.description;
        lastStatusIndicator.value = data.status.indicator || '';
        pollingInterval.value = fastPollingInterval.value; // 2 minutes
        getVrcStatusSummary();
    }

    /**
     * @returns {Promise<void>}
     */
    async function getVrcStatusSummary() {
        const response = await queryStatus('summary');
        if (!response) return;
        if (response.status !== 200) {
            console.error('Failed to fetch VRChat status summary', response);
            return;
        }
        const data = JSON.parse(response.data);
        let summary = '';
        for (const component of data.components) {
            if (component.status !== 'operational') {
                summary += `${component.name}, `;
            }
        }
        if (summary.endsWith(', ')) {
            summary = summary.slice(0, -2);
        }
        lastStatusSummary.value = summary;
    }

    watch(
        () => vrcxStore.isBrowserFocused,
        (newValue) => {
            if (newValue) {
                if (Date.now() - lastTimeFetched.value > 60 * 1000) {
                    getVrcStatus();
                }
            }
        }
    );

    /**
     * @returns {void}
     */
    function init() {
        getVrcStatus();
        setInterval(() => {
            const interval = vrcxStore.isBrowserFocused ? pollingInterval.value : slowPollingInterval.value;
            if (Date.now() - lastTimeFetched.value > interval) {
                getVrcStatus();
            }
        }, fastPollingInterval.value);
    }

    async function queryStatus(name) {
        try {
            return await webApiService.execute({
                url: `${vrcStatusApiUrl}/${name}.json`,
                method: 'GET',
                headers: { Referer: 'https://vrcx.app' }
            });
        } catch {
            // Docker can be unreachable or waiting for a replacement pairing.
            // Do not infer a VRChat outage or try the public service directly.
            lastTimeFetched.value = Date.now();
            pollingInterval.value = fastPollingInterval.value;
            return null;
        }
    }

    init();

    return {
        lastStatus,
        lastStatusIndicator,
        lastStatusTime,
        lastStatusSummary,
        statusText,
        hasIssue,
        isMajor,
        openStatusPage,
        getVrcStatus
    };
});
