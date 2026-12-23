<template>
    <div class="grid h-full w-full place-content-center gap-4 text-center">
        <strong class="text-xl">VRCX</strong>
        <p>Opening your account…</p>
        <Button variant="outline" @click="fallback">Use native mode</Button>
    </div>
</template>
<script setup>
    import { watch } from 'vue';
    import { useRouter } from 'vue-router';
    import { watchState } from '@/services/watchState';
    import { Button } from '@/components/ui/button';
    const router = useRouter();
    watch(
        () => watchState.isLoggedIn,
        (ready) => {
            if (ready) router.replace({ name: 'feed' });
        },
        { immediate: true }
    );
    const fallback = () => window.vrcxMobile.call('native');
</script>
