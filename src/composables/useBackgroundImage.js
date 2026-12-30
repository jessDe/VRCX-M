import { ref, watch } from 'vue';

// CSS url() bypasses the image element hook. Resolve remote backgrounds
// first and discard late replies when the selected profile or emoji changes.
export function useBackgroundImage(source) {
    const image = ref('');
    watch(
        source,
        async (url, _, onCleanup) => {
            if (!window.vrcxMobile?.serverAccount || !/^https:\/\//i.test(url)) {
                image.value = url;
                return;
            }
            image.value = '';
            let current = true;
            onCleanup(() => (current = false));
            const data = await window.vrcxMobile.serverImage(url).catch(() => '');
            if (current) image.value = data;
        },
        { immediate: true }
    );
    return image;
}
