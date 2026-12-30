<template>
    <SettingsGroup :title="t('view.settings.image_cache.header')">
        <div ref="panel" class="flex flex-col gap-3 py-1 text-sm">
            <div class="flex items-center justify-between gap-2">
                <span class="font-medium tabular-nums" aria-live="polite">{{ usageLabel }}</span>
                <Button
                    variant="ghost"
                    size="icon-sm"
                    :disabled="busy"
                    :aria-label="t('common.actions.refresh')"
                    @click="update()">
                    <RefreshCw aria-hidden="true" />
                </Button>
            </div>
            <template v-if="info">
                <Progress v-if="info.limitMiB" :model-value="percent" :aria-label="usageLabel" />
                <form class="flex flex-wrap items-center gap-2" @submit.prevent="update(true)">
                    <label class="mr-auto" for="image-cache-limit">{{ t('view.settings.image_cache.limit') }}</label>
                    <div class="flex items-center gap-2">
                        <Input
                            id="image-cache-limit"
                            v-model.number="limit"
                            class="w-24 tabular-nums"
                            type="number"
                            inputmode="numeric"
                            min="0"
                            :max="info.maxMiB"
                            step="1"
                            required
                            :aria-invalid="!valid"
                            :disabled="saving"
                            @input="saved = false" />
                        <Button type="submit" size="sm" :disabled="busy || !valid || limit === info.limitMiB">
                            {{ t('view.settings.image_cache.save') }}
                        </Button>
                    </div>
                </form>
                <p v-if="!valid" class="text-destructive" role="alert">
                    {{ t('view.settings.image_cache.range', { max: info.maxMiB }) }}
                </p>
                <p class="text-xs leading-relaxed text-muted-foreground">{{ t('view.settings.image_cache.hint') }}</p>
            </template>
            <p v-if="error" role="alert" class="text-destructive">{{ error }}</p>
            <p v-else-if="saved" role="status" class="text-sm text-primary">
                {{ t('view.settings.image_cache.saved') }}
            </p>
        </div>
    </SettingsGroup>
</template>

<script setup>
    import { computed, onMounted, ref } from 'vue';
    import { useElementVisibility, useIntervalFn } from '@vueuse/core';
    import { useI18n } from 'vue-i18n';
    import { RefreshCw } from 'lucide-vue-next';
    import { Button } from '@/components/ui/button';
    import { Input } from '@/components/ui/input';
    import { Progress } from '@/components/ui/progress';
    import SettingsGroup from './SettingsGroup.vue';

    const { t } = useI18n();
    const panel = ref(null);
    const visible = useElementVisibility(panel);
    const info = ref(null);
    const limit = ref(0);
    const busy = ref(false);
    const saving = ref(false);
    const saved = ref(false);
    const error = ref('');
    const valid = computed(
        () => Number.isInteger(limit.value) && limit.value >= 0 && limit.value <= info.value?.maxMiB
    );
    const percent = computed(() => Math.min(100, (100 * info.value.usedBytes) / (info.value.limitMiB * 1048576)));
    const usageLabel = computed(() => {
        if (!info.value) return t('view.settings.image_cache.usage');
        const { usedBytes, limitMiB } = info.value;
        const used =
            usedBytes > 0 && usedBytes < 1048576
                ? Math.ceil(usedBytes / 1024) + ' KiB'
                : (usedBytes / 1048576).toFixed(1) + ' MiB';
        return t(limitMiB ? 'view.settings.image_cache.used' : 'view.settings.image_cache.off', {
            used,
            limit: limitMiB
        });
    });

    async function update(save = false) {
        if (busy.value || (save && (!valid.value || limit.value === info.value.limitMiB))) return;
        busy.value = true;
        saving.value = save;
        try {
            const raw = save ? await AppApi.SetImageCacheLimit(limit.value) : await AppApi.GetImageCacheUsage();
            const next = JSON.parse(raw);
            // A usage refresh must not replace an edit in progress.
            if (save || !info.value || limit.value === info.value.limitMiB) limit.value = next.limitMiB;
            info.value = next;
            if (save) saved.value = true;
            error.value = '';
        } catch {
            error.value = t(save ? 'view.settings.image_cache.save_error' : 'view.settings.image_cache.read_error');
        } finally {
            busy.value = false;
            saving.value = false;
        }
    }

    onMounted(() => update());
    useIntervalFn(() => {
        if (visible.value && !document.hidden && !error.value) void update();
    }, 5000);
</script>
